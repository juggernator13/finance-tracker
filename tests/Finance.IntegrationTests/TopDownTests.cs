using System.Net;
using System.Net.Http.Json;

using Finance.Contracts;
using Finance.Import;
using Finance.Web;

namespace Finance.IntegrationTests;

/// Шаг 1. Настоящие: клиент и Gateway. Все сервисы за ними заменены заглушками.
[Trait("Approach", "TopDown")]
public class TopDown1_ClientAndGateway
{
    private static (UiClient Ui, StubHandler Services) Start(Func<HttpRequestMessage, HttpResponseMessage> answer)
    {
        var stub = new StubHandler(answer);
        var names = new[] { "identity", "accounts", "import", "categorization", "reports" };
        return (new UiClient(Hosts.Gateway(names.ToDictionary(n => n, _ => (HttpMessageHandler)stub))), stub);
    }

    private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };

    [Fact]
    public async Task Token_from_login_is_sent_to_the_service()
    {
        string token = Hosts.Token(Guid.NewGuid());
        var (ui, services) = Start(r => r.RequestUri!.AbsolutePath == "/api/auth/login"
            ? Json(new { accessToken = token, refreshToken = "r" })
            : Json(new[] { new { id = Guid.NewGuid(), name = "Карта", currency = "RUB" } }));

        await ui.Api.LoginAsync("a@example.com", "Secret123");
        var accounts = await ui.Api.GetAccountsAsync();

        Assert.Equal("Карта", Assert.Single(accounts).Name);
        Assert.Equal("accounts", services.Requests[1].RequestUri!.Host);
        Assert.Equal(token, services.Requests[1].Headers.Authorization?.Parameter);
    }

    [Fact]
    public async Task Without_token_gateway_answers_401_itself()
    {
        var (ui, services) = Start(_ => Json(Array.Empty<object>()));

        var response = await ui.CreateClient("").GetAsync("api/accounts");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(services.Requests);
    }

    [Fact]
    public async Task Internal_endpoints_are_not_reachable_from_outside()
    {
        var (ui, services) = Start(_ => Json(new { }));
        ui.Auth.Login(Hosts.Token(Guid.NewGuid()));

        var response = await ui.Http().PostAsJsonAsync("internal/transactions/import", new { });

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Empty(services.Requests);
    }

    [Fact]
    public async Task Service_error_text_reaches_the_client()
    {
        var (ui, _) = Start(_ => new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("Incorrect Name") });
        ui.Auth.Login(Hosts.Token(Guid.NewGuid()));

        var ex = await Assert.ThrowsAsync<Exception>(() => ui.Api.CreateAccountAsync("", "RUB"));

        Assert.Equal("400: Incorrect Name", ex.Message);
    }
}

/// Шаг 2. Добавлен Import со своей базой. Accounts и шина сообщений заменены заглушками.
[Trait("Approach", "TopDown")]
public class TopDown2_Import : IDisposable
{
    private readonly StubBus _bus = new();
    private readonly StubAccounts _accounts = new();
    private readonly ServiceHost<ImportService> _import;
    private readonly UiClient _ui;

    public TopDown2_Import()
    {
        _import = Hosts.Import(_bus, _accounts);
        _ui = new UiClient(Hosts.Gateway(new() { ["import"] = _import.Handler }));
        _ui.Auth.Login(Hosts.Token(Guid.NewGuid()));
    }

    public void Dispose() => _import.Dispose();

    private Task<HttpResponseMessage> Upload(string csv) => Data.Upload(_ui.Http(), Guid.NewGuid(), csv);

    [Fact]
    public async Task Statement_is_parsed_and_sent_to_categorization()
    {
        var batch = await _ui.Api.UploadAsync(Guid.NewGuid(), null, new CsvFile(Data.Bank1));

        Assert.Equal(("bank1", "Categorizing", 4, 4), (batch.Format, batch.Status, batch.TotalRows, batch.Created));
        var message = Assert.IsType<CategorizeBatch>(Assert.Single(_bus.Published));
        Assert.Equal([-1250.50m, 85000m, -150m, -150m], message.Items.Select(i => i.Amount));
    }

    [Fact]
    public async Task Foreign_account_gives_404()
    {
        _accounts.IsOwner = false;

        Assert.Equal(HttpStatusCode.NotFound, (await Upload(Data.Bank1)).StatusCode);
    }

    [Fact]
    public async Task Broken_row_gives_400_with_line_number()
    {
        var response = await Upload(Data.Bank1Rows("20.10.2026;Кофе;-150,00", "21.10.2026;Кофе;abc"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("Line 3", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Accounts_error_while_saving_marks_import_failed()
    {
        _accounts.ImportError = new HttpRequestException("500");

        await Upload(Data.Bank1);

        Assert.Equal("Failed", Assert.Single(await _ui.Api.GetImportsAsync()).Status);
    }

    [Fact]
    public async Task Accounts_timeout_marks_import_failed()
    {
        _accounts.ImportError = new TaskCanceledException("timeout"); // так HttpClient сообщает о тайм-ауте

        await Upload(Data.Bank1);

        Assert.Equal("Failed", Assert.Single(await _ui.Api.GetImportsAsync()).Status);
    }

    [Fact]
    public async Task Accounts_unavailable_from_the_start_marks_import_failed()
    {
        _accounts.OwnerError = new HttpRequestException("Connection refused");

        await Upload(Data.Bank1);

        Assert.Equal("Failed", Assert.Single(await _ui.Api.GetImportsAsync()).Status);
    }

    [Fact]
    public async Task Broker_unavailable_marks_import_failed()
    {
        _bus.FailTimes = 1;

        await Upload(Data.Bank1);

        var batch = Assert.Single(await _ui.Api.GetImportsAsync());
        Assert.Equal("Failed", batch.Status);
        Assert.StartsWith("Message broker unavailable", batch.Error);
    }
}

/// Шаг 3. Добавлен Accounts со своей базой, Import ходит в него настоящим клиентом. Заглушкой осталась шина.
[Trait("Approach", "TopDown")]
public class TopDown3_ImportAndAccounts : IDisposable
{
    private readonly StubBus _bus = new();
    private readonly ServiceHost<Finance.AccountsTransactions.AccountService> _accounts;
    private readonly ServiceHost<ImportService> _import;
    private readonly UiClient _ui;

    public TopDown3_ImportAndAccounts()
    {
        _accounts = Hosts.Accounts(_bus);
        _import = Hosts.Import(_bus, () => _accounts.Handler);
        _ui = new UiClient(Hosts.Gateway(new() { ["import"] = _import.Handler, ["accounts"] = _accounts.Handler }));
        _ui.Auth.Login(Hosts.Token(Guid.NewGuid()));
    }

    public void Dispose()
    {
        _import.Dispose();
        _accounts.Dispose();
    }

    [Fact]
    public async Task Imported_rows_are_visible_in_the_account()
    {
        var account = await WholeSystem.NewAccount(_ui);

        var batch = await _ui.Api.UploadAsync(account, null, new CsvFile(Data.Bank2));

        var saved = await _ui.Api.GetTransactionsAsync(account);
        Assert.Equal(4, batch.Created);
        Assert.Equal([-35.99m, -12.40m, -12.40m, 2500m], saved.Select(t => t.Amount).Order());
    }

    [Fact]
    public async Task Second_upload_creates_nothing_and_sends_no_message()
    {
        var account = await WholeSystem.NewAccount(_ui);
        await _ui.Api.UploadAsync(account, null, new CsvFile(Data.Bank1));

        var second = await _ui.Api.UploadAsync(account, null, new CsvFile(Data.Bank1));

        Assert.Equal(("Completed", 0, 4), (second.Status, second.Created, second.Skipped));
        Assert.Equal(4, (await _ui.Api.GetTransactionsAsync(account)).Count);
        Assert.Single(_bus.Published);
    }

    [Fact]
    public async Task Import_into_another_users_account_changes_nothing()
    {
        var account = await WholeSystem.NewAccount(_ui);
        var stranger = new UiClient(Hosts.Gateway(new() { ["import"] = _import.Handler }));
        stranger.Auth.Login(Hosts.Token(Guid.NewGuid()));

        await Assert.ThrowsAsync<Exception>(() => stranger.Api.UploadAsync(account, null, new CsvFile(Data.Bank1)));

        Assert.Empty(await _ui.Api.GetTransactionsAsync(account));
        Assert.Empty(_bus.Published);
    }
}

/// Шаг 4. Заглушек нет: добавлены Identity, Categorization, Reports, RabbitMQ и Redis.
[Collection("Вся система")]
[Trait("Approach", "TopDown")]
public class TopDown4_WholeSystem(WholeSystem system)
{
    [Fact]
    public async Task Uploaded_statement_ends_up_in_the_report()
    {
        var ui = await system.NewUser();
        var account = await WholeSystem.NewAccount(ui);

        var batch = await WholeSystem.Import_(ui, account, Data.Bank1);
        var report = await WholeSystem.Report(ui, 2026, 10, r => r.Count == 3);

        Assert.Equal("Completed", batch.Status);
        Assert.Equal(
            [("Зарплата", 0m, 85000m), ("Кафе и рестораны", 300m, 0m), ("Продукты", 1250.50m, 0m)],
            report.Select(r => (r.CategoryName, r.Expense, r.Income)).OrderBy(r => r.CategoryName));
    }
}
