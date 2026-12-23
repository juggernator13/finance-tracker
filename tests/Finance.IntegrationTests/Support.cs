using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;

using Finance.Contracts;
using Finance.Import;
using Finance.Messaging;
using Finance.Web;

using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.Tokens;

using RabbitMQ.Client;

using Yarp.ReverseProxy.Forwarder;

namespace Finance.IntegrationTests;

/// Адреса PostgreSQL, RabbitMQ и Redis. По умолчанию localhost, run-tests.sh передаёт адреса контейнеров.
public static class Env
{
    private static string Get(string name, string fallback) => Environment.GetEnvironmentVariable(name) ?? fallback;

    public static readonly string PostgresHost = Get("IT_POSTGRES", "localhost");
    public static readonly string RabbitHost = Get("IT_RABBIT", "localhost");
    public static readonly string RedisHost = Get("IT_REDIS", "localhost");

    public static string NewDb(string name) =>
        $"Host={PostgresHost};Username=postgres;Password=test;Database=it_{name}_{Guid.NewGuid():N};Maximum Pool Size=10";
}

/// Настоящий сервис со своим Program.cs, запущенный внутри теста.
public class ServiceHost<TMarker>(Dictionary<string, string> settings, Action<IServiceCollection>? replace = null)
    : WebApplicationFactory<TMarker> where TMarker : class
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Production");
        foreach (var (key, value) in settings) builder.UseSetting(key, value);
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<ILoggerFactory>(); // журналы шести сервисов мешают читать результат тестов
            services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
            replace?.Invoke(services);
        });
    }

    public HttpMessageHandler Handler => new ErrorsAs500(Server.CreateHandler());

    public HttpClient Http(Guid? userId = null)
    {
        var http = new HttpClient(Handler) { BaseAddress = new Uri("http://localhost/") };
        if (userId != null)
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Hosts.Token(userId.Value));
        return http;
    }

    public async Task Scoped<T>(Func<T, Task> action) where T : notnull
    {
        using var scope = Services.CreateScope();
        await action(scope.ServiceProvider.GetRequiredService<T>());
    }

    public async Task<R> Scoped<T, R>(Func<T, Task<R>> action) where T : notnull
    {
        using var scope = Services.CreateScope();
        return await action(scope.ServiceProvider.GetRequiredService<T>());
    }

    public Task Deliver<TMessage>(TMessage message) =>
        Scoped<IMessageHandler<TMessage>>(h => h.HandleAsync(message, new MessageContext(Guid.NewGuid().ToString(), null)));
}

/// TestServer пробрасывает необработанное исключение в клиент, а Kestrel отвечает 500. Делаем как Kestrel.
public class ErrorsAs500(HttpMessageHandler inner) : DelegatingHandler(inner)
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        try
        {
            return await base.SendAsync(request, token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new HttpResponseMessage(HttpStatusCode.InternalServerError) { RequestMessage = request };
        }
    }
}

public class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
{
    public List<HttpRequestMessage> Requests { get; } = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        lock (Requests) Requests.Add(request);
        return Task.FromResult(answer(request));
    }
}

public class StubBus : IMessageBus
{
    public List<object> Published { get; } = [];
    public int FailTimes { get; set; }

    public Task PublishAsync<T>(T message, string? correlationId = null)
    {
        if (FailTimes-- > 0) throw new InvalidOperationException("broker is down");
        Published.Add(message!);
        return Task.CompletedTask;
    }
}

public class StubAccounts : IAccountsClient
{
    public bool IsOwner { get; set; } = true;
    public Exception? OwnerError { get; set; }
    public Exception? ImportError { get; set; }

    public Task<bool> IsOwnerAsync(Guid userId, Guid accountId) =>
        OwnerError != null ? throw OwnerError : Task.FromResult(IsOwner);

    public Task<ImportResult> ImportAsync(Guid batchId, Guid userId, Guid accountId, List<NormalizedRow> rows)
    {
        if (ImportError != null) throw ImportError;
        var items = rows.Select(r => new TransactionItem(Guid.NewGuid(), accountId, r.Date, r.Amount, r.Description)).ToList();
        return Task.FromResult(new ImportResult(items.Count, 0, items));
    }
}

public static class Hosts
{
    private const string Key = "integration_tests_signing_key_0123456789";

    private static Dictionary<string, string> Settings(string? db = null)
    {
        var s = new Dictionary<string, string>
        {
            ["Jwt:Issuer"] = "it",
            ["Jwt:Audience"] = "it",
            ["Jwt:SigningKey"] = Key,
            ["RabbitMq:Host"] = Env.RabbitHost,
            ["RabbitMq:User"] = "test",
            ["RabbitMq:Password"] = "test",
            ["Redis:ConnectionString"] = $"{Env.RedisHost}:6379",
            ["Services:Accounts:BaseUrl"] = "http://accounts/"
        };
        if (db != null) s["ConnectionStrings:Default"] = Env.NewDb(db);
        return s;
    }

    /// С заглушкой шины сервис не подключается к RabbitMQ: сообщения доставляет сам тест.
    private static void UseBus(IServiceCollection services, IMessageBus? bus)
    {
        if (bus == null) return;
        foreach (var d in services.Where(d => d.ServiceType == typeof(IHostedService)
                     && d.ImplementationFactory?.Method.DeclaringType?.Assembly == typeof(IMessageBus).Assembly).ToList())
            services.Remove(d);
        services.RemoveAll<IMessageBus>();
        services.AddSingleton(bus);
    }

    public static ServiceHost<Finance.Identity.AuthService> Identity() => new(Settings("identity"));

    public static ServiceHost<Finance.AccountsTransactions.AccountService> Accounts(IMessageBus? bus = null) =>
        new(Settings("accounts"), s => UseBus(s, bus));

    public static ServiceHost<Finance.Categorization.RuleService> Categorization(IMessageBus? bus = null) =>
        new(Settings("categorization"), s => UseBus(s, bus));

    public static ServiceHost<Finance.ReportsBudgets.ReportService> Reports(IMessageBus? bus = null, string? redis = null)
    {
        var settings = Settings("reports");
        if (redis != null) settings["Redis:ConnectionString"] = redis;
        return new(settings, s => UseBus(s, bus));
    }

    /// Import со стабом клиента Accounts
    public static ServiceHost<ImportService> Import(IMessageBus? bus, IAccountsClient accounts) =>
        new(Settings("import"), s =>
        {
            UseBus(s, bus);
            s.RemoveAll<IAccountsClient>();
            s.AddSingleton(accounts);
        });

    /// Import с настоящим AccountsClient, запросы которого идут в handler
    public static ServiceHost<ImportService> Import(IMessageBus? bus, Func<HttpMessageHandler> accounts) =>
        new(Settings("import"), s =>
        {
            UseBus(s, bus);
            s.AddHttpClient<IAccountsClient, AccountsClient>().ConfigurePrimaryHttpMessageHandler(accounts);
        });

    public static ServiceHost<Program> Gateway(Dictionary<string, HttpMessageHandler> services) =>
        new(Settings(), s =>
        {
            s.RemoveAll<IForwarderHttpClientFactory>();
            s.AddSingleton<IForwarderHttpClientFactory>(new ForwarderFactory(services));
        });

    /// Адреса сервисов берутся из appsettings Gateway, подменяется только сеть
    private class ForwarderFactory(Dictionary<string, HttpMessageHandler> services) : IForwarderHttpClientFactory
    {
        public HttpMessageInvoker CreateClient(ForwarderHttpClientContext context) => new(new ByHost(services));
    }

    private class ByHost(Dictionary<string, HttpMessageHandler> services) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            new HttpMessageInvoker(services[request.RequestUri!.Host], false).SendAsync(request, token);
    }

    public static string Token(Guid userId)
    {
        var credentials = new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(Key)), SecurityAlgorithms.HmacSha256);
        return new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken("it", "it",
            [new Claim("sub", userId.ToString()), new Claim("role", "User")],
            expires: DateTime.UtcNow.AddMinutes(15), signingCredentials: credentials));
    }
}

/// Клиентская часть Finance.Web: тот же класс FinanceApi, которым пользуются страницы.
public class UiClient : IHttpClientFactory
{
    private readonly ServiceHost<Program> _gateway;
    public AuthState Auth { get; } = new();
    public FinanceApi Api { get; }

    public UiClient(ServiceHost<Program> gateway)
    {
        _gateway = gateway;
        Api = new FinanceApi(this, Auth);
    }

    public HttpClient CreateClient(string name) =>
        new(_gateway.Handler) { BaseAddress = new Uri("http://localhost/") };

    /// Для разделов, которых нет в веб-клиенте (правила, бюджеты)
    public HttpClient Http()
    {
        var http = CreateClient("gateway");
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Auth.Token);
        return http;
    }
}

public class CsvFile(string text) : IBrowserFile
{
    private readonly byte[] _bytes = Encoding.UTF8.GetBytes(text);
    public string Name => "statement.csv";
    public DateTimeOffset LastModified => DateTimeOffset.UtcNow;
    public long Size => _bytes.Length;
    public string ContentType => "text/csv";
    public Stream OpenReadStream(long maxAllowedSize = 512000, CancellationToken cancellationToken = default) => new MemoryStream(_bytes);
}

public static class Data
{
    public static readonly string Bank1 = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "samples", "bank1.csv"));
    public static readonly string Bank2 = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "samples", "bank2.csv"));

    public static string Bank1Rows(params string[] rows) => "Дата операции;Описание;Сумма\n" + string.Join("\n", rows);

    public static async Task<HttpResponseMessage> Upload(HttpClient http, Guid accountId, string csv)
    {
        using var content = new MultipartFormDataContent
        {
            { new StringContent(accountId.ToString()), "accountId" },
            { new ByteArrayContent(Encoding.UTF8.GetBytes(csv)), "file", "statement.csv" }
        };
        return await http.PostAsync("api/imports", content);
    }

    public static async Task<Guid> NewAccount(HttpClient http)
    {
        var response = await http.PostAsJsonAsync("api/accounts", new { name = "Карта", currency = "RUB" });
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<AccountDto>())!.Id;
    }
}

public static class Wait
{
    public static async Task<T> For<T>(Func<Task<T>> read, Func<T, bool> ready, int seconds = 15)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (true)
        {
            var value = await read();
            if (ready(value) || DateTime.UtcNow > until) return value;
            await Task.Delay(100);
        }
    }
}

/// Вся система без заглушек: клиент, Gateway, пять сервисов, PostgreSQL, RabbitMQ, Redis.
/// Очереди в RabbitMQ общие, поэтому такая система в прогоне одна.
public class WholeSystem : IAsyncLifetime
{
    public ServiceHost<Finance.Identity.AuthService> Identity { get; } = Hosts.Identity();
    public ServiceHost<Finance.AccountsTransactions.AccountService> Accounts { get; } = Hosts.Accounts();
    public ServiceHost<Finance.Categorization.RuleService> Categorization { get; } = Hosts.Categorization();
    public ServiceHost<Finance.ReportsBudgets.ReportService> Reports { get; } = Hosts.Reports();
    public ServiceHost<ImportService> Import { get; private set; } = null!;
    public ServiceHost<Program> Gateway { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        Import = Hosts.Import(null, () => Accounts.Handler);
        Gateway = Hosts.Gateway(new()
        {
            ["identity"] = Identity.Handler,
            ["accounts"] = Accounts.Handler,
            ["import"] = Import.Handler,
            ["categorization"] = Categorization.Handler,
            ["reports"] = Reports.Handler
        });
        _ = Gateway.Server;
        await WaitForConsumers("categorization.CategorizeBatch", "import.TransactionsCategorized",
            "import.CategorizationFailed", "accounts.TransactionsCategorized", "reports.TransactionsCategorized");
    }

    public static ConnectionFactory Rabbit => new() { HostName = Env.RabbitHost, UserName = "test", Password = "test" };

    private static async Task WaitForConsumers(params string[] queues)
    {
        await using var connection = await Rabbit.CreateConnectionAsync();
        foreach (var queue in queues)
        {
            uint consumers = await Wait.For(async () =>
            {
                try
                {
                    await using var channel = await connection.CreateChannelAsync();
                    return (await channel.QueueDeclarePassiveAsync(queue)).ConsumerCount;
                }
                catch (RabbitMQ.Client.Exceptions.OperationInterruptedException) { return 0u; }
            }, n => n > 0, 30);
            if (consumers == 0) throw new InvalidOperationException($"Нет получателя у очереди {queue}");
        }
    }

    public async Task<UiClient> NewUser()
    {
        string email = $"{Guid.NewGuid():N}@example.com";
        var ui = new UiClient(Gateway);
        var response = await ui.CreateClient("").PostAsJsonAsync("api/auth/register", new { email, password = "Secret123" });
        response.EnsureSuccessStatusCode();
        await ui.Api.LoginAsync(email, "Secret123");
        return ui;
    }

    public static async Task<Guid> NewAccount(UiClient ui)
    {
        await ui.Api.CreateAccountAsync("Карта", "RUB");
        return (await ui.Api.GetAccountsAsync()).Single().Id;
    }

    /// Загружает выписку и ждёт конечного статуса
    public static async Task<Finance.Web.ImportBatchDto> Import_(UiClient ui, Guid account, string csv)
    {
        var batch = await ui.Api.UploadAsync(account, null, new CsvFile(csv));
        return await Wait.For(async () => (await ui.Api.GetImportsAsync()).Single(b => b.Id == batch.Id),
            b => b.Status is "Completed" or "Failed");
    }

    /// Reports получает сообщение независимо от Import, поэтому отчёт тоже ждём
    public static Task<List<Finance.Web.CategoryReportItem>> Report(UiClient ui, int year, int month,
        Func<List<Finance.Web.CategoryReportItem>, bool> ready) =>
        Wait.For(() => ui.Api.GetCategoryReportAsync(year, month), ready);

    public async Task DisposeAsync()
    {
        await Gateway.DisposeAsync();
        await Import.DisposeAsync();
        await Accounts.DisposeAsync();
        await Categorization.DisposeAsync();
        await Reports.DisposeAsync();
        await Identity.DisposeAsync();
    }
}

[CollectionDefinition("Вся система")]
public class WholeSystemCollection : ICollectionFixture<WholeSystem>;
