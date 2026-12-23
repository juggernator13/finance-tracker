using System.Net;
using System.Net.Http.Json;

using Finance.AccountsTransactions;
using Finance.Categorization;
using Finance.Contracts;
using Finance.Import;
using Finance.ReportsBudgets;

using Microsoft.EntityFrameworkCore;

using Tx = Finance.AccountsTransactions;

namespace Finance.IntegrationTests;

/// Уровень 1. Модули без базы и сети, соединённые друг с другом.
[Trait("Approach", "BottomUp")]
public class BottomUp1_Modules
{
    private static readonly StatementParserFactory Parsers = new([new Bank1CsvParser(), new Bank2CsvParser()]);

    [Theory]
    [InlineData("bank1")]
    [InlineData("bank2")]
    public void Every_row_of_a_sample_gets_its_own_hash(string bank)
    {
        string csv = bank == "bank1" ? Data.Bank1 : Data.Bank2;
        var account = Guid.NewGuid();

        var parser = Parsers.Resolve(null, CsvValueNormalizer.GetHeader(csv));
        var rows = OrdinalAssigner.Assign(parser.Parse(csv));
        var hashes = rows.Select(r => TransactionHasher.Compute(account, r.Date, r.Amount, r.Description, r.Ordinal));

        Assert.Equal(bank, parser.Format);
        Assert.Equal(4, hashes.Distinct().Count());
    }

    [Fact]
    public void Hash_does_not_depend_on_how_the_amount_is_written()
    {
        var account = Guid.NewGuid();
        var rows = new Bank1CsvParser().Parse(Data.Bank1Rows("21.10.2026;Кофе;-150", "21.10.2026;Кофе;-150,00"));

        var hashes = rows.Select(r => TransactionHasher.Compute(account, r.Date, r.Amount, r.Description, 0));

        Assert.Single(hashes.Distinct());
    }
}

/// Уровень 2. Сервисы вместе с настоящими PostgreSQL и Redis.
[Trait("Approach", "BottomUp")]
public class BottomUp2_ServicesAndStorage : IDisposable
{
    private readonly StubBus _bus = new();
    private readonly List<IDisposable> _hosts = [];
    private readonly Guid _user = Guid.NewGuid();

    private T Use<T>(T host) where T : IDisposable
    {
        _hosts.Add(host);
        return host;
    }

    public void Dispose() => _hosts.ForEach(h => h.Dispose());

    private static List<Tx.ImportItem> Items() =>
        OrdinalAssigner.Assign(new Bank1CsvParser().Parse(Data.Bank1))
            .Select(r => new Tx.ImportItem(r.Date, r.Amount, r.Description, r.Ordinal)).ToList();

    [Fact]
    public async Task Same_batch_is_saved_once()
    {
        var accounts = Use(Hosts.Accounts(_bus));
        var account = await accounts.Scoped<AccountService, AccountDto>(s => s.CreateAsync(_user, "Карта", "RUB"));

        var first = await accounts.Scoped<TransactionService, Tx.ImportResult>(s => s.AddBatchAsync(_user, account.Id, Guid.NewGuid(), Items()));
        var second = await accounts.Scoped<TransactionService, Tx.ImportResult>(s => s.AddBatchAsync(_user, account.Id, Guid.NewGuid(), Items()));

        Assert.Equal((4, 0, 0, 4), (first.Created, first.Skipped, second.Created, second.Skipped));
        Assert.Equal(4, await accounts.Scoped<AccountsDbContext, int>(db => db.Transactions.CountAsync()));
    }

    [Fact]
    public async Task Update_saves_the_new_description()
    {
        var accounts = Use(Hosts.Accounts(_bus));
        var account = await accounts.Scoped<AccountService, AccountDto>(s => s.CreateAsync(_user, "Карта", "RUB"));
        var date = new DateOnly(2026, 10, 20);
        var added = await accounts.Scoped<TransactionService, TransactionDto>(s => s.AddAsync(_user, account.Id, new(date, -10, "Кофе")));

        await accounts.Scoped<TransactionService, TransactionDto>(s => s.UpdateAsync(_user, added.Id, new(date, -20, "Такси")));

        var saved = await accounts.Scoped<AccountsDbContext, Transaction>(db => db.Transactions.SingleAsync());
        Assert.Equal((-20m, "Такси"), (saved.Amount, saved.Description));
    }

    [Fact]
    public async Task Seeded_rules_cover_both_samples()
    {
        var categorization = Use(Hosts.Categorization(_bus));
        var names = new Dictionary<string, string>
        {
            ["Пятёрочка"] = "Продукты", ["Зарплата"] = "Зарплата", ["Кофе"] = "Кафе и рестораны",
            ["Amazon, Inc."] = "Покупки", ["Salary"] = "Зарплата", ["Uber"] = "Транспорт", ["Непонятно что"] = "Прочее"
        };

        foreach (var (description, expected) in names)
        {
            var result = await categorization.Scoped<RuleService, PreviewResult>(s => s.PreviewAsync(_user, description));
            Assert.Equal(expected, result.CategoryName);
        }
    }

    [Fact]
    public async Task Rule_cannot_point_to_another_users_category()
    {
        var categorization = Use(Hosts.Categorization(_bus));
        var foreign = await categorization.Scoped<CategoryService, CategoryDto>(s => s.CreateAsync(Guid.NewGuid(), "Чужая"));

        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            categorization.Scoped<RuleService, RuleDto>(s => s.CreateAsync(_user, foreign.Id, "кофе", false, 100)));
    }

    [Fact]
    public async Task Report_is_built_from_the_database_when_redis_is_down()
    {
        var reports = Use(Hosts.Reports(_bus, redis: "127.0.0.1:1"));
        var item = new CategorizedItem(Guid.NewGuid(), Guid.NewGuid(), new DateOnly(2026, 10, 20), -100, Guid.NewGuid(), "Кафе");
        await reports.Scoped<AggregateService, List<AggregateChange>>(s => s.ApplyAsync(_user, [item]));

        var report = await reports.Scoped<ReportService, List<CategoryReportItem>>(s => s.GetByCategoryAsync(_user, 2026, 10));

        Assert.Equal(100m, Assert.Single(report).Expense);
    }

    [Fact]
    public async Task Report_does_not_wait_long_for_a_dead_redis()
    {
        var reports = Use(Hosts.Reports(_bus, redis: "127.0.0.1:1"));
        _ = reports.Server;
        var watch = System.Diagnostics.Stopwatch.StartNew();

        await reports.Scoped<ReportService, List<CategoryReportItem>>(s => s.GetByCategoryAsync(_user, 2026, 10));

        Assert.InRange(watch.Elapsed.TotalSeconds, 0, 3);
    }
}

/// Уровень 3. Обработчики сообщений поверх сервисов и баз. RabbitMQ нет, сообщение передаёт тест.
[Trait("Approach", "BottomUp")]
public class BottomUp3_MessageHandlers : IDisposable
{
    private readonly StubBus _bus = new();
    private readonly List<IDisposable> _hosts = [];
    private readonly Guid _user = Guid.NewGuid();
    private static readonly DateOnly Date = new(2026, 10, 20);

    private T Use<T>(T host) where T : IDisposable
    {
        _hosts.Add(host);
        return host;
    }

    public void Dispose() => _hosts.ForEach(h => h.Dispose());

    private TransactionsCategorized Message(decimal amount = -100, Guid? category = null) =>
        new(Guid.NewGuid(), _user, [new CategorizedItem(Guid.NewGuid(), Guid.NewGuid(), Date, amount, category ?? Guid.NewGuid(), "Кафе")]);

    private Task<List<CategoryReportItem>> Report(ServiceHost<ReportService> reports) =>
        reports.Scoped<ReportService, List<CategoryReportItem>>(s => s.GetByCategoryAsync(_user, 2026, 10));

    [Fact]
    public async Task Categorize_batch_answers_with_categories()
    {
        var categorization = Use(Hosts.Categorization(_bus));

        await categorization.Deliver(new CategorizeBatch(Guid.NewGuid(), _user,
            [new TransactionItem(Guid.NewGuid(), Guid.NewGuid(), Date, -150, "Кофе с собой")]));

        var answer = Assert.IsType<TransactionsCategorized>(Assert.Single(_bus.Published));
        Assert.Equal("Кафе и рестораны", Assert.Single(answer.Items).CategoryName);
    }

    [Fact]
    public async Task Accounts_handler_does_not_touch_other_users_transactions()
    {
        var accounts = Use(Hosts.Accounts(_bus));
        var owner = Guid.NewGuid();
        var account = await accounts.Scoped<AccountService, AccountDto>(s => s.CreateAsync(owner, "Карта", "RUB"));
        var tx = await accounts.Scoped<TransactionService, TransactionDto>(s => s.AddAsync(owner, account.Id, new(Date, -10, "Кофе")));

        await accounts.Deliver(new TransactionsCategorized(Guid.NewGuid(), _user,
            [new CategorizedItem(tx.Id, account.Id, Date, -10, Guid.NewGuid(), "Кафе")]));

        Assert.Null((await accounts.Scoped<AccountsDbContext, Transaction>(db => db.Transactions.SingleAsync())).CategoryId);
    }

    [Fact]
    public async Task Reports_handler_updates_an_already_cached_report()
    {
        var reports = Use(Hosts.Reports(_bus));
        var category = Guid.NewGuid();
        await reports.Deliver(Message(-100, category));
        Assert.Equal(100m, Assert.Single(await Report(reports)).Expense); // отчёт попал в кэш

        await reports.Deliver(Message(-50, category));

        Assert.Equal(150m, Assert.Single(await Report(reports)).Expense);
    }

    [Fact]
    public async Task Same_message_delivered_twice_is_counted_once()
    {
        var reports = Use(Hosts.Reports(_bus));
        var message = Message();

        await reports.Deliver(message);
        await reports.Deliver(message);

        Assert.Equal(100m, Assert.Single(await Report(reports)).Expense);
    }

    [Fact]
    public async Task Retry_after_a_failed_publish_does_not_double_the_total()
    {
        var reports = Use(Hosts.Reports(_bus));
        var message = Message();
        await reports.Scoped<BudgetService, BudgetDto>(s => s.CreateAsync(_user, message.Items[0].CategoryId, "Кафе", 50));
        _bus.FailTimes = 1;

        // так же поступает RabbitMqConsumerService: при ошибке вызывает обработчик ещё раз
        await Assert.ThrowsAsync<InvalidOperationException>(() => reports.Deliver(message));
        await reports.Deliver(message);

        Assert.Equal(100m, Assert.Single(await Report(reports)).Expense);
        Assert.Equal(100m, Assert.IsType<BudgetExceeded>(Assert.Single(_bus.Published)).Spent);
    }
}

/// Уровень 4. Контроллеры каждого сервиса по HTTP: авторизация, коды ответов, JSON.
[Trait("Approach", "BottomUp")]
public class BottomUp4_Controllers : IDisposable
{
    private readonly StubBus _bus = new();
    private readonly List<IDisposable> _hosts = [];
    private readonly Guid _user = Guid.NewGuid();

    private T Use<T>(T host) where T : IDisposable
    {
        _hosts.Add(host);
        return host;
    }

    public void Dispose() => _hosts.ForEach(h => h.Dispose());

    [Fact]
    public async Task Another_users_account_gives_404()
    {
        var accounts = Use(Hosts.Accounts(_bus));
        var account = await Data.NewAccount(accounts.Http(_user));

        var response = await accounts.Http(Guid.NewGuid()).GetAsync($"api/accounts/{account}/transactions");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Empty_account_name_gives_400()
    {
        var accounts = Use(Hosts.Accounts(_bus));

        var response = await accounts.Http(_user).PostAsJsonAsync("api/accounts", new { name = " ", currency = "RUB" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Rule_with_unknown_category_gives_404()
    {
        var categorization = Use(Hosts.Categorization(_bus));

        var response = await categorization.Http(_user).PostAsJsonAsync("api/rules",
            new { categoryId = Guid.NewGuid(), pattern = "кофе", isRegex = false, priority = 100 });

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Budget_shows_spending_of_the_current_month()
    {
        var reports = Use(Hosts.Reports(_bus));
        var category = Guid.NewGuid();
        await reports.Deliver(new TransactionsCategorized(Guid.NewGuid(), _user,
            [new CategorizedItem(Guid.NewGuid(), Guid.NewGuid(), DateOnly.FromDateTime(DateTime.UtcNow), -150, category, "Кафе")]));

        var response = await reports.Http(_user).PostAsJsonAsync("api/budgets", new { categoryId = category, categoryName = "Кафе", limit = 100 });
        var budget = await response.Content.ReadFromJsonAsync<BudgetDto>();

        Assert.Equal(new BudgetDto(budget!.Id, category, "Кафе", 100, 150, 150, true), budget);
    }

    [Theory]
    [InlineData("api/accounts")]
    [InlineData("api/transactions")]
    public async Task Accounts_api_requires_a_token(string url)
    {
        var accounts = Use(Hosts.Accounts(_bus));

        var response = url == "api/accounts"
            ? await accounts.Http().GetAsync(url)
            : await accounts.Http().DeleteAsync($"{url}/{Guid.NewGuid()}");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }
}

/// Уровень 5. Сверху добавлены Gateway и клиент.
[Trait("Approach", "BottomUp")]
public class BottomUp5_GatewayAndClient
{
    [Fact]
    public async Task Client_creates_account_and_manages_transactions()
    {
        using var accounts = Hosts.Accounts(new StubBus());
        var ui = new UiClient(Hosts.Gateway(new() { ["accounts"] = accounts.Handler }));
        ui.Auth.Login(Hosts.Token(Guid.NewGuid()));

        var account = await WholeSystem.NewAccount(ui);
        await ui.Api.AddTransactionAsync(account, new DateOnly(2026, 10, 20), -99.90m, "Кофе");
        var added = Assert.Single(await ui.Api.GetTransactionsAsync(account));
        await ui.Api.DeleteTransactionAsync(account, added.Id);

        Assert.Equal((-99.90m, "Кофе"), (added.Amount, added.Description));
        Assert.Empty(await ui.Api.GetTransactionsAsync(account));
    }
}
