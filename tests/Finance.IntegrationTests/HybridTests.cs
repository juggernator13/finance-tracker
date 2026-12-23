using System.Net;
using System.Net.Http.Json;
using System.Text;

using Finance.Contracts;
using Finance.Messaging;
using Finance.ReportsBudgets;

using RabbitMQ.Client;

namespace Finance.IntegrationTests;

/// Сценарии через все уровни: клиент, Gateway, сервисы, очередь, базы, кэш.
[Collection("Вся система")]
[Trait("Approach", "Hybrid")]
public class HybridTests(WholeSystem system)
{
    private static Dictionary<string, decimal> Expenses(IEnumerable<Finance.Web.CategoryReportItem> report) =>
        report.Where(r => r.Expense != 0).ToDictionary(r => r.CategoryName, r => r.Expense);

    [Fact]
    public async Task Statements_of_two_banks_add_up_in_one_report()
    {
        var ui = await system.NewUser();
        var account = await WholeSystem.NewAccount(ui);

        await WholeSystem.Import_(ui, account, Data.Bank1);
        await WholeSystem.Import_(ui, account, Data.Bank2);

        var report = await WholeSystem.Report(ui, 2026, 10, r => r.Count == 5);
        Assert.Equal(87500m, report.Single(r => r.CategoryName == "Зарплата").Income);
        Assert.Equal(24.80m, Expenses(report)["Транспорт"]);
        Assert.Equal(1611.29m, Assert.Single(await ui.Api.GetMonthlyReportAsync(2026)).Expense);
    }

    [Fact]
    public async Task Repeated_upload_does_not_change_the_report()
    {
        var ui = await system.NewUser();
        var account = await WholeSystem.NewAccount(ui);
        await WholeSystem.Import_(ui, account, Data.Bank1);
        var before = await WholeSystem.Report(ui, 2026, 10, r => r.Count == 3);

        var second = await WholeSystem.Import_(ui, account, Data.Bank1);
        await Barrier(ui, account);

        Assert.Equal(("Completed", 4), (second.Status, second.Skipped));
        Assert.Equal(before, await ui.Api.GetCategoryReportAsync(2026, 10));
    }

    [Fact]
    public async Task Users_see_only_their_own_data()
    {
        var owner = await system.NewUser();
        var stranger = await system.NewUser();
        var account = await WholeSystem.NewAccount(owner);
        await WholeSystem.Import_(owner, account, Data.Bank1);
        await WholeSystem.Report(owner, 2026, 10, r => r.Count == 3);

        var upload = await Data.Upload(stranger.Http(), account, Data.Bank2);

        Assert.Equal(HttpStatusCode.NotFound, upload.StatusCode);
        Assert.Empty(await stranger.Api.GetAccountsAsync());
        Assert.Empty(await stranger.Api.GetCategoryReportAsync(2026, 10));
        Assert.Equal(4, (await owner.Api.GetTransactionsAsync(account)).Count);
    }

    [Fact]
    public async Task Users_own_rule_beats_the_common_one()
    {
        var ui = await system.NewUser();
        var account = await WholeSystem.NewAccount(ui);
        var category = await (await ui.Http().PostAsJsonAsync("api/categories", new { name = "Кофейни" }))
            .Content.ReadFromJsonAsync<Finance.Categorization.CategoryDto>();
        await ui.Http().PostAsJsonAsync("api/rules", new { categoryId = category!.Id, pattern = "кофе", isRegex = false, priority = 100 });

        await WholeSystem.Import_(ui, account, Data.Bank1);

        var report = await WholeSystem.Report(ui, 2026, 10, r => r.Count == 3);
        Assert.Equal(300m, Expenses(report)["Кофейни"]);
    }

    [Fact]
    public async Task Rule_with_foreign_category_does_not_break_import()
    {
        var other = await system.NewUser();
        var foreign = await (await other.Http().PostAsJsonAsync("api/categories", new { name = "Чужая" }))
            .Content.ReadFromJsonAsync<Finance.Categorization.CategoryDto>();
        var ui = await system.NewUser();
        var account = await WholeSystem.NewAccount(ui);
        await ui.Http().PostAsJsonAsync("api/rules", new { categoryId = foreign!.Id, pattern = "кофе", isRegex = false, priority = 100 });

        var batch = await WholeSystem.Import_(ui, account, Data.Bank1);

        Assert.Equal(("Completed", null), (batch.Status, batch.Error));
    }

    [Fact]
    public async Task Message_redelivered_by_the_broker_is_counted_once()
    {
        var ui = await system.NewUser();
        var account = await WholeSystem.NewAccount(ui);
        var user = Guid.Parse(new System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler().ReadJwtToken(ui.Auth.Token).Subject);
        var message = new TransactionsCategorized(Guid.NewGuid(), user,
            [new CategorizedItem(Guid.NewGuid(), account, new DateOnly(2026, 10, 1), -100, Guid.NewGuid(), "Кафе")]);
        var bus = (IMessageBus)system.Categorization.Services.GetService(typeof(IMessageBus))!;

        await bus.PublishAsync(message);
        await bus.PublishAsync(message);
        await Barrier(ui, account);

        Assert.Equal(100m, Assert.Single(await ui.Api.GetCategoryReportAsync(2026, 10)).Expense);
    }

    [Fact]
    public async Task Five_simultaneous_uploads_save_the_statement_once()
    {
        var ui = await system.NewUser();
        var account = await WholeSystem.NewAccount(ui);

        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Data.Upload(ui.Http(), account, Data.Bank1)));
        await Barrier(ui, account);

        Assert.Equal(4, (await ui.Api.GetTransactionsAsync(account)).Count(t => t.Date.Month == 10));
        Assert.Equal(300m, Expenses(await ui.Api.GetCategoryReportAsync(2026, 10))["Кафе и рестораны"]);
    }

    [Fact]
    public async Task Budget_becomes_exceeded_after_import()
    {
        var ui = await system.NewUser();
        var account = await WholeSystem.NewAccount(ui);
        var categories = await ui.Http().GetFromJsonAsync<List<Finance.Categorization.CategoryDto>>("api/categories");
        var cafe = categories!.Single(c => c.Name == "Кафе и рестораны");
        await ui.Http().PostAsJsonAsync("api/budgets", new { categoryId = cafe.Id, categoryName = cafe.Name, limit = 200 });

        await WholeSystem.Import_(ui, account, Data.Bank1Rows($"{DateTime.UtcNow:dd.MM.yyyy};Кофе;-250,00"));

        var budgets = await Wait.For(async () => (await ui.Http().GetFromJsonAsync<List<BudgetDto>>("api/budgets"))!, b => b[0].Spent > 0);
        Assert.Equal((250m, true), (budgets[0].Spent, budgets[0].IsExceeded));
    }

    [Fact]
    public async Task Unreadable_message_does_not_stop_the_queue()
    {
        await using var connection = await WholeSystem.Rabbit.CreateConnectionAsync();
        await using var channel = await connection.CreateChannelAsync();
        await channel.BasicPublishAsync("finance", nameof(CategorizeBatch), Encoding.UTF8.GetBytes("не JSON"));
        var ui = await system.NewUser();
        var account = await WholeSystem.NewAccount(ui);

        var batch = await WholeSystem.Import_(ui, account, Data.Bank1);

        Assert.Equal("Completed", batch.Status);
        Assert.True((await channel.QueueDeclarePassiveAsync("finance.dead")).MessageCount > 0);
    }

    /// Accounts заменён заглушкой, которая отвечает 503, Import и Gateway настоящие
    [Fact]
    public async Task Accounts_outage_is_visible_in_import_history()
    {
        using var import = Hosts.Import(new StubBus(), () => new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        var ui = new UiClient(Hosts.Gateway(new() { ["import"] = import.Handler }));
        ui.Auth.Login(Hosts.Token(Guid.NewGuid()));

        await Data.Upload(ui.Http(), Guid.NewGuid(), Data.Bank1);

        Assert.Equal("Failed", Assert.Single(await ui.Api.GetImportsAsync()).Status);
    }

    [Fact]
    [Trait("Known", "Open")]
    public async Task Report_matches_the_account_after_delete_and_repeated_upload()
    {
        var ui = await system.NewUser();
        var account = await WholeSystem.NewAccount(ui);
        await WholeSystem.Import_(ui, account, Data.Bank1);
        await WholeSystem.Report(ui, 2026, 10, r => r.Count == 3);
        var food = (await ui.Api.GetTransactionsAsync(account)).Single(t => t.Description == "Пятёрочка");

        await ui.Api.DeleteTransactionAsync(account, food.Id);
        await WholeSystem.Import_(ui, account, Data.Bank1);
        await Barrier(ui, account);

        Assert.Equal(1250.50m, Expenses(await ui.Api.GetCategoryReportAsync(2026, 10))["Продукты"]);
    }

    [Fact]
    [Trait("Known", "Open")]
    public async Task Manual_transaction_is_included_in_the_report()
    {
        var ui = await system.NewUser();
        var account = await WholeSystem.NewAccount(ui);

        await ui.Api.AddTransactionAsync(account, new DateOnly(2026, 10, 20), -500, "Такси");
        await Barrier(ui, account);

        Assert.Equal(500m, (await ui.Api.GetCategoryReportAsync(2026, 10)).Sum(r => r.Expense));
    }

    /// Очередь отчётов обрабатывает сообщения по одному и по порядку. Когда в отчёте появилась
    /// операция за другой месяц, все предыдущие сообщения уже обработаны.
    private static async Task Barrier(UiClient ui, Guid account)
    {
        await WholeSystem.Import_(ui, account, Data.Bank1Rows("01.03.2026;Аренда;-1,00"));
        Assert.NotEmpty(await WholeSystem.Report(ui, 2026, 3, r => r.Count > 0));
    }
}
