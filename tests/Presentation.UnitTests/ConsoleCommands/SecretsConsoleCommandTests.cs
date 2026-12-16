// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.UnitTests.ConsoleCommands;

using System.Security.Claims;
using System.Text;
using BridgingIT.DevKit.Presentation.Web.ConsoleCommands.Dashboard;
using BridgingIT.DevKit.Presentation.Web.Dashboard;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;

/// <summary>Exercises the real console binder, command history and browser channel with disposable secrets.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~SecretsConsoleCommandTests</code></example>
[Collection("Secrets console history")]
public sealed class SecretsConsoleCommandTests
{
    private const string Value = "test credential [red]not markup[/]";

    /// <summary>Verifies explicit, idempotent registration on the selected provider.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~AddConsoleCommands_OptIn</code></example>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AddConsoleCommands_OptIn_RegistersEachCommandOnce(bool enabled)
    {
        var services = new ServiceCollection();
        services.AddSecrets(s => s.WithInMemory().AddConsoleCommands(enabled).AddConsoleCommands(enabled));
        using var host = services.BuildServiceProvider();

        var commands = host.GetServices<IConsoleCommand>().OfType<IGroupedConsoleCommand>().Where(c => c.GroupName == "secrets").ToArray();

        commands.Length.ShouldBe(enabled ? 15 : 0);
        commands.Select(c => c.Name).Distinct().Count().ShouldBe(commands.Length);
        commands.All(c => c.IsWebConsoleEnabled).ShouldBeTrue();
    }

    /// <summary>Checks that normal inspection never exposes stored values or descriptions.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~ExecuteAsync_Inspection</code></example>
    [Theory]
    [InlineData("secrets status", "InMemory")]
    [InlineData("secrets health", "Healthy")]
    [InlineData("secrets list --prefix shipping --take 1", "Next page")]
    [InlineData("secret info shipping-key", "shipping-key")]
    [InlineData("secrets refresh shipping-key", "shipping-key")]
    [InlineData("secrets invalidate shipping-key", "invalidated")]
    public async Task ExecuteAsync_Inspection_PrintsMetadataOnly(string line, string expected)
    {
        using var host = CreateHost();
        var output = new StringWriter();
        var sut = new ConsoleCommandExecutor();

        var result = await sut.ExecuteAsync(line, Terminal(output), host, ConsoleCommandExecutionSource.Terminal);

        result.Succeeded.ShouldBeTrue(result.Error);
        var text = output.ToString();
        text.ShouldContain(expected);
        text.ShouldNotContain("test credential");
        text.ShouldNotContain("private description");
        text.ShouldNotContain("private revision");
    }

    /// <summary>Confirms that denied operations, unsupported capabilities and malformed input leave the value intact.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~ExecuteAsync_InvalidOperation</code></example>
    [Theory]
    [InlineData("secrets delete shipping-key", "confirm")]
    [InlineData("secrets delete shipping-key --confirm=false", "confirm")]
    [InlineData("secrets disable shipping-key", "SecretDenied")]
    [InlineData("secrets versions shipping-key", "SecretUnsupported")]
    [InlineData("secrets set shipping-key rejected-inline-test-value", "Never include")]
    [InlineData("secrets info missing", "SecretMissing")]
    [InlineData("secrets list --take 0", "page size")]
    public async Task ExecuteAsync_InvalidOperation_FailsWithoutChangingTheStore(string line, string error)
    {
        using var host = CreateHost(writes: false);
        var output = new StringWriter();
        var sut = new ConsoleCommandExecutor();

        var result = await sut.ExecuteAsync(line, Terminal(output), host, ConsoleCommandExecutionSource.Terminal);

        result.Succeeded.ShouldBeFalse();
        result.Error.ShouldContain(error);
        output.ToString().ShouldNotContain("rejected-inline-test-value");
        ConsoleCommandHistory.GetAll().ShouldNotContain(s => s.Contains("rejected-inline-test-value"));
        var actual = await host.GetRequiredService<ISecretProvider>().GetAsync("shipping-key");
        actual.Value.Reveal().ShouldBe(Value);
    }

    /// <summary>Checks that browser execution without a trusted caller cannot fall back to terminal behavior.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~ExecuteAsync_WebWithoutCaller</code></example>
    [Fact]
    public async Task ExecuteAsync_WebWithoutCaller_DeniesCommands()
    {
        using var host = CreateHost();
        var sut = new ConsoleCommandExecutor();

        var result = await sut.ExecuteAsync("secrets disable shipping-key", Terminal(new StringWriter()), host, ConsoleCommandExecutionSource.Web);

        result.Error.ShouldBe("Command failed: SecretDenied");
    }

    /// <summary>Validates read and management access independently of the provider's write switch.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~ExecuteAsync_BrowserPolicy</code></example>
    [Theory]
    [InlineData("guest", true, "secrets list", false)]
    [InlineData("reader", true, "secrets list", true)]
    [InlineData("reader", true, "secrets refresh shipping-key", false)]
    [InlineData("reader", true, "secrets set shipping-key", false)]
    [InlineData("manager", false, "secrets set shipping-key", false)]
    [InlineData("manager", true, "secrets set shipping-key", true)]
    public async Task ExecuteAsync_BrowserPolicy_ControlsAccessAndProtectsPrompt(string role, bool writes, string line, bool allowed)
    {
        using var host = CreateHost(writes);
        var client = new BrowserClient();
        var output = new StringWriter();
        var sut = new ConsoleCommandExecutor();

        var result = await sut.ExecuteAsync(line, Browser(host, role, output, client), host, ConsoleCommandExecutionSource.Web);

        result.Succeeded.ShouldBe(allowed, result.Error);
        var changes = allowed && line.StartsWith("secrets set", StringComparison.Ordinal);
        client.Prompted.ShouldBe(changes);
        var actual = await host.GetRequiredService<ISecretProvider>().GetAsync("shipping-key");
        actual.Value.Reveal().ShouldBe(changes ? BrowserClient.NewValue : Value);
        output.ToString().ShouldNotContain(BrowserClient.NewValue);
        ConsoleCommandHistory.GetAll().ShouldContain(line);
        ConsoleCommandHistory.GetAll().ShouldNotContain(entry => entry.Contains(BrowserClient.NewValue));
    }

    /// <summary>Checks explicit mutations against the same service used by application code.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~ExecuteAsync_BrowserManagement</code></example>
    [Fact]
    public async Task ExecuteAsync_BrowserManagement_ChangesAvailabilityAndDeletesOnlyWithConfirmation()
    {
        using var host = CreateHost();
        var console = Browser(host, "manager", new StringWriter(), new BrowserClient());
        var reader = host.GetRequiredService<ISecretProvider>();
        var sut = new ConsoleCommandExecutor();
        async Task<string> Execute(string action)
        {
            var result = await sut.ExecuteAsync("secrets " + action, console, host, ConsoleCommandExecutionSource.Web);
            result.Succeeded.ShouldBeTrue(result.Error);
            return SecretFailure.Code(await reader.GetAsync("shipping-key"));
        }

        (await Execute("disable shipping-key")).ShouldBe("SecretDisabled");
        (await Execute("enable shipping-key")).ShouldBe("Success");
        (await Execute("delete shipping-key --confirm")).ShouldBe("SecretMissing");
    }

    /// <summary>Verifies download isolation and rejects server-side file paths passed from a browser.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~GenerateKey_Browser</code></example>
    [Fact]
    public async Task GenerateKey_Browser_DownloadsPrivatelyWithoutWritingServerFiles()
    {
        using var host = CreateHost();
        var client = new BrowserClient();
        var output = new StringWriter();
        var console = Browser(host, "manager", output, client);
        var sut = new ConsoleCommandExecutor();
        var path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());

        var denied = await sut.ExecuteAsync(["secrets", "generate-key", path], console, host, ConsoleCommandExecutionSource.Web);
        denied.Succeeded.ShouldBeFalse();
        File.Exists(path).ShouldBeFalse();
        var result = await sut.ExecuteAsync("secrets generate-key", console, host, ConsoleCommandExecutionSource.Web);

        result.Succeeded.ShouldBeTrue(result.Error);
        Convert.FromBase64String(client.Download).Length.ShouldBe(32);
        output.ToString().Contains(client.Download).ShouldBeFalse();
        ConsoleCommandHistory.GetAll().Any(line => line.Contains(client.Download)).ShouldBeFalse();
    }

    /// <summary>Verifies that generated keys are fresh, work with the configuration provider, and cannot overwrite a file.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~GenerateKey_Terminal</code></example>
    [Fact]
    public async Task GenerateKey_Terminal_CreatesOneUsableKeyWithoutOverwrite()
    {
        using var host = CreateHost();
        var folder = Directory.CreateTempSubdirectory("bdk-secret");
        var path = Path.Combine(folder.FullName, "key file");
        var output = new StringWriter();
        var sut = new ConsoleCommandExecutor();
        try
        {
            var command = new[] { "secrets", "generate-key", path };
            var result = await sut.ExecuteAsync(command, Terminal(output), host, ConsoleCommandExecutionSource.Terminal);
            result.Succeeded.ShouldBeTrue(result.Error);
            var key = await File.ReadAllTextAsync(path);
            Convert.FromBase64String(key).Length.ShouldBe(32);
            (key == SecretEncryption.GenerateMasterKey()).ShouldBeFalse();
            if (!OperatingSystem.IsWindows())
            {
                File.GetUnixFileMode(path).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            var repeated = await sut.ExecuteAsync(command, Terminal(output), host, ConsoleCommandExecutionSource.Terminal);
            repeated.Succeeded.ShouldBeFalse();
            (await File.ReadAllTextAsync(path) == key).ShouldBeTrue();
            output.ToString().Contains(key).ShouldBeFalse();
            using var configuration = new ConfigurationManager
            {
                ["Secrets:Provider"] = "InMemory",
                ["Secrets:Encryption:Enabled"] = "true",
                ["Secrets:Encryption:ActiveKeyId"] = "test",
                ["Secrets:Encryption:Keys:test"] = key
            };
            var services = new ServiceCollection().AddSecrets(configuration);
            using var first = services.BuildServiceProvider();
            var encrypted = await first.GetRequiredService<ISecretEncryptionService>().EncryptAsync(Value, "test");
            encrypted.IsSuccess.ShouldBeTrue();
            using var second = services.BuildServiceProvider();
            var decrypted = await second.GetRequiredService<ISecretEncryptionService>().DecryptAsync(encrypted.Value, "test");
            decrypted.Value.ShouldBe(Value);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    /// <summary>Exercises the default clear and explicit retention against an isolated history file.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~HistoryClear_NoOptions</code></example>
    [Fact]
    public async Task HistoryClear_NoOptions_ClearsMemoryAndTheFile()
    {
        ConsoleCommandHistory.Initialize(Guid.NewGuid().ToString("N"));
        try
        {
            using var host = new ServiceCollection().AddTransient<IConsoleCommand, HistoryClearConsoleCommand>().BuildServiceProvider();
            var console = Terminal(new StringWriter());
            ConsoleCommandHistory.Append("secrets status");
            ConsoleCommandHistory.Append("secrets list");
            var sut = new ConsoleCommandExecutor();
            var trim = await sut.ExecuteAsync("history clear --keep-last 1", console, host, ConsoleCommandExecutionSource.Web);
            trim.Succeeded.ShouldBeTrue(trim.Error);
            ConsoleCommandHistory.Reload();
            ConsoleCommandHistory.GetAll().ShouldBe(["secrets list"]);

            var clear = await sut.ExecuteAsync("history clear", console, host, ConsoleCommandExecutionSource.Web);

            clear.Succeeded.ShouldBeTrue(clear.Error);
            ConsoleCommandHistory.GetAll().ShouldBeEmpty();
            File.Exists(ConsoleCommandHistory.FilePath).ShouldBeFalse();
        }
        finally
        {
            ConsoleCommandHistory.ClearKeepLast(0);
            ConsoleCommandHistory.Initialize(System.Reflection.Assembly.GetEntryAssembly()?.GetName().Name);
        }
    }

    private static ServiceProvider CreateHost(bool writes = true)
    {
        var services = new ServiceCollection();
        services.AddSingleton(new DashboardEndpointsOptions());
        services.AddAuthorization(options =>
        {
            options.AddPolicy("view", policy => policy.RequireRole("reader", "manager"));
            options.AddPolicy("manage", policy => policy.RequireRole("manager"));
        });
        services.AddSecrets(s => s.WithInMemory([
            new SecretRecord(new("shipping-key", Revision: "private revision", Description: "private description"), Encoding.UTF8.GetBytes(Value)),
            SecretRecord.FromText("shipping-other", Value)
        ]).AllowSecretOperations(writes).AddConsoleCommands().WithDashboard(d => d.WithReadPolicy("view").WithManagementPolicy("manage")));
        return services.BuildServiceProvider();
    }

    private static IAnsiConsole Terminal(StringWriter output) =>
        AnsiConsole.Create(new AnsiConsoleSettings { Out = new AnsiConsoleOutput(output), Interactive = InteractionSupport.No });

    private static IAnsiConsole Browser(ServiceProvider host, string role, StringWriter output, BrowserClient client) =>
        AnsiConsole.Create(new AnsiConsoleSettings
        {
            Out = new SignalRAnsiConsoleOutput((text, _) => output.WriteAsync(text), 120, 32, default)
            {
                Request = new DefaultHttpContext
                {
                    RequestServices = host,
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, role)], "test"))
                },
                Caller = client
            }
        });

    private sealed class BrowserClient : ISingleClientProxy
    {
        public const string NewValue = "private prompt input";

        public string Download { get; private set; }

        public bool Prompted { get; private set; }

        public Task<T> InvokeCoreAsync<T>(string method, object[] args, CancellationToken cancellationToken)
        {
            method.ShouldBe("console.readSecret");
            this.Prompted = true;
            return Task.FromResult((T)(object)NewValue);
        }

        public Task SendCoreAsync(string method, object[] args, CancellationToken cancellationToken)
        {
            method.ShouldBe("console.downloadKey");
            this.Download = (string)args.Single();
            return Task.CompletedTask;
        }
    }
}

/// <summary>Prevents concurrent tests from replacing the process-wide history during clear.</summary>
/// <example><code>[Collection("Secrets console history")]</code></example>
[CollectionDefinition("Secrets console history", DisableParallelization = true)]
public sealed class SecretsConsoleHistoryCollection;
