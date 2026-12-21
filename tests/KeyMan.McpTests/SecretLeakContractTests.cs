using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using KeyMan.Mcp;
using KeyMan.Models;
using KeyMan.Services;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

/// <summary>
/// Contract tests for issue #19: a recognizable fake secret (canary) must never appear in MCP tool
/// results, error messages, stack traces, console/log output or the metadata file, except through the
/// interfaces that are designed to hand the secret to the local user (CLI "get", clipboard copy).
/// Real Credential Manager entries are only created under random GUID ids and are always removed.
/// </summary>
internal static class SecretLeakContractTests
{
    private const string CanaryPrefix = "KEYMAN-TEST-CANARY-";

    // Every MCP tool must be listed here with its access model. A new tool fails the test until classified.
    private static readonly Dictionary<string, string> McpToolAccessModel = new(StringComparer.Ordinal)
    {
        ["keyman_list"] = "metadata-only",
        ["keyman_remove"] = "metadata-only",
        ["keyman_copy"] = "secret-to-local-clipboard-only",
        ["keyman_register_from_clipboard"] = "secret-from-local-source-only",
        ["keyman_register_from_environment"] = "secret-from-local-source-only"
    };

    // Every CLI command must be listed here. Only "get" is allowed to print the secret to stdout.
    private static readonly Dictionary<string, string> CliCommandAccessModel = new(StringComparer.Ordinal)
    {
        ["register"] = "metadata-only-output",
        ["list"] = "metadata-only-output",
        ["remove"] = "metadata-only-output",
        ["copy"] = "secret-to-local-clipboard-only",
        ["get"] = "secret-to-stdout"
    };

    public static async Task RunAsync()
    {
        var failures = new List<string>();
        await Section("model separation", failures, () => { VerifyModelSeparation(failures); return Task.CompletedTask; });
        await Section("in-process MCP results and error paths", failures, () => VerifyInProcessAsync(failures));
        await Section("MCP protocol results, errors and server logs", failures, () => VerifyProtocolAsync(failures));
        await Section("CLI output and error paths", failures, () => VerifyCliAsync(failures));

        if (failures.Count > 0)
        {
            throw new InvalidOperationException("Secret leak contract violated:" + Environment.NewLine +
                string.Join(Environment.NewLine, failures.Select(failure => " - " + failure)));
        }

        Console.WriteLine("PASS: secret leak contract (MCP results, error paths, logs, metadata file, CLI output)");
    }

    private static async Task Section(string name, List<string> failures, Func<Task> body)
    {
        try
        {
            await body();
        }
        catch (Exception exception)
        {
            // Never echo exception text that could carry the canary; the type and a scrubbed message are enough.
            failures.Add($"[{name}] test raised {exception.GetType().Name}: {Scrub(exception.Message)}");
        }
    }

    // ---------------------------------------------------------------- model separation

    private static void VerifyModelSeparation(List<string> failures)
    {
        var secretLikeName = new[] { "secret", "token", "password", "apikey", "credentialvalue", "plaintext" };

        static bool LooksSecret(string name, string[] markers) =>
            markers.Any(marker => name.Contains(marker, StringComparison.OrdinalIgnoreCase));

        foreach (var type in new[] { typeof(CredentialSummary), typeof(OperationResult), typeof(CredentialEntry) })
        {
            foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                Check(failures, !LooksSecret(property.Name, secretLikeName),
                    $"{type.Name}.{property.Name} looks like a secret-bearing member.");
                Check(failures, property.PropertyType != typeof(System.Security.SecureString) && property.PropertyType != typeof(byte[]),
                    $"{type.Name}.{property.Name} must not carry raw secret bytes.");
            }
        }

        Check(failures,
            typeof(CredentialSummary).GetProperties().Select(p => p.Name).Order().SequenceEqual(new[] { "Environment", "ExpiresOn", "Name", "Service" }),
            "CredentialSummary (MCP list/entry model) must expose exactly Name, Service, Environment, ExpiresOn.");
        Check(failures,
            typeof(OperationResult).GetProperties().Select(p => p.Name).Order().SequenceEqual(new[] { "Entry", "Message", "Success" }),
            "OperationResult (MCP mutation model) must expose exactly Success, Message, Entry.");
        Check(failures, typeof(OperationResult).GetProperty("Entry")!.PropertyType == typeof(CredentialSummary),
            "OperationResult.Entry must be the metadata-only CredentialSummary, not the internal CredentialEntry.");

        var toolMethods = typeof(KeyManTools).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Select(method => (method, attribute: method.GetCustomAttribute<McpServerToolAttribute>()))
            .Where(pair => pair.attribute is not null)
            .ToList();
        var toolNames = toolMethods.Select(pair => pair.attribute!.Name ?? pair.method.Name).ToHashSet(StringComparer.Ordinal);
        Check(failures, toolNames.SetEquals(McpToolAccessModel.Keys),
            "MCP tool set changed (" + string.Join(", ", toolNames.Order()) + "). Classify the new tool in McpToolAccessModel and review it for secret exposure.");

        foreach (var (method, attribute) in toolMethods)
        {
            var returnType = method.ReturnType.IsGenericType ? method.ReturnType.GetGenericArguments()[0] : method.ReturnType;
            Check(failures, returnType == typeof(OperationResult) || returnType == typeof(IReadOnlyList<CredentialSummary>),
                $"{attribute!.Name}: tool must return only OperationResult or a CredentialSummary list, not {returnType.Name}.");
            foreach (var parameter in method.GetParameters())
            {
                Check(failures, !LooksSecret(parameter.Name!, secretLikeName),
                    $"{attribute.Name}: parameter '{parameter.Name}' would accept a secret through MCP.");
            }
        }

        Check(failures, McpToolAccessModel["keyman_list"] == "metadata-only" &&
                typeof(KeyManTools).GetMethod(nameof(KeyManTools.ListAsync))!.GetCustomAttribute<McpServerToolAttribute>()!.ReadOnly,
            "keyman_list must stay marked ReadOnly.");
    }

    // ---------------------------------------------------------------- in-process MCP tools

    private static async Task VerifyInProcessAsync(List<string> failures)
    {
        var canary = NewCanary();
        var directory = NewDirectory("InProcess");
        var vaultPath = Path.Combine(directory, "vault.json");
        var metadata = new MetadataStore(vaultPath);
        var credentials = new WindowsCredentialStore();
        var clipboard = new TestClipboard();
        var tools = new KeyManTools(metadata, credentials, clipboard);
        var variable = "KEYMAN_LEAK_TEST_" + Guid.NewGuid().ToString("N");
        var capturedOut = new StringWriter();
        var capturedError = new StringWriter();
        var originalOut = Console.Out;
        var originalError = Console.Error;
        var transcript = new StringBuilder();

        try
        {
            Console.SetOut(capturedOut);
            Console.SetError(capturedError);
            Environment.SetEnvironmentVariable(variable, canary);

            var registered = await tools.RegisterFromEnvironmentAsync("Leak contract", variable, "LeakService", "Test", "non-secret note");
            transcript.AppendLine(Serialize(registered));
            Check(failures, registered.Success, "Registration did not succeed.");

            transcript.AppendLine(Serialize(await tools.ListAsync()));
            transcript.AppendLine(Serialize(await tools.ListAsync("Leak")));

            var copied = await tools.CopyAsync("Leak contract", "LeakService", "Test");
            transcript.AppendLine(Serialize(copied));
            Check(failures, clipboard.Text == canary, "Copy must hand the secret to the local clipboard adapter (contract sanity check).");

            // Forced replacement result and exception paths.
            var replacement = NewCanary();
            clipboard.WriteText(replacement);
            transcript.AppendLine(Serialize(await tools.RegisterFromClipboardAsync("Leak contract", "LeakService", "Test", force: true)));

            await CaptureAsync(transcript, failures, "duplicate without force",
                () => tools.RegisterFromEnvironmentAsync("Leak contract", variable, "LeakService", "Test"));
            await CaptureAsync(transcript, failures, "missing environment variable",
                () => tools.RegisterFromEnvironmentAsync("Leak contract", "KEYMAN_LEAK_TEST_MISSING_" + Guid.NewGuid().ToString("N")));
            await CaptureAsync(transcript, failures, "invalid expiration",
                () => tools.RegisterFromEnvironmentAsync("Leak invalid", variable, expiresOn: "not-a-date"));
            await CaptureAsync(transcript, failures, "entry not found", () => tools.CopyAsync("No such entry " + Guid.NewGuid().ToString("N")));
            await CaptureAsync(transcript, failures, "entry not found (remove)", () => tools.RemoveAsync("No such entry " + Guid.NewGuid().ToString("N")));
            await CaptureAsync(transcript, failures, "empty clipboard", async () =>
            {
                clipboard.WriteText(string.Empty);
                return await tools.RegisterFromClipboardAsync("Leak empty");
            });

            // Credential Manager rejects secrets over 1,280 characters; the thrown error must not echo them.
            var oversize = canary + new string('x', 1300);
            clipboard.WriteText(oversize);
            await CaptureAsync(transcript, failures, "oversize secret", () => tools.RegisterFromClipboardAsync("Leak oversize"));
            Environment.SetEnvironmentVariable(variable, oversize);
            await CaptureAsync(transcript, failures, "oversize secret from environment", () => tools.RegisterFromEnvironmentAsync("Leak oversize env", variable));
            Environment.SetEnvironmentVariable(variable, canary);

            // Metadata write failure after the credential was written (rollback path).
            File.SetAttributes(vaultPath, FileAttributes.ReadOnly);
            try
            {
                clipboard.WriteText(canary);
                await CaptureAsync(transcript, failures, "read-only vault (new entry)", () => tools.RegisterFromClipboardAsync("Leak readonly"));
                await CaptureAsync(transcript, failures, "read-only vault (forced replacement)",
                    () => tools.RegisterFromClipboardAsync("Leak contract", "LeakService", "Test", force: true));
                await CaptureAsync(transcript, failures, "read-only vault (remove)", () => tools.RemoveAsync("Leak contract", "LeakService", "Test"));
            }
            finally
            {
                File.SetAttributes(vaultPath, FileAttributes.Normal);
            }

            transcript.AppendLine(Serialize(await tools.RemoveAsync("Leak contract", "LeakService", "Test")));

            var vaultText = File.Exists(vaultPath) ? await File.ReadAllTextAsync(vaultPath) : string.Empty;
            AssertNoLeak(failures, "in-process MCP tool results and exception text", transcript.ToString(), canary, replacement);
            AssertNoLeak(failures, "metadata file (vault.json)", vaultText, canary, replacement);
            AssertNoLeak(failures, "console output captured during MCP tool calls", capturedOut + capturedError.ToString(), canary, replacement);
            AssertNoLeak(failures, "temporary files next to the metadata file", ReadAllText(directory), canary, replacement);
        }
        finally
        {
            Console.SetOut(originalOut);
            Console.SetError(originalError);
            Environment.SetEnvironmentVariable(variable, null);
            await CleanupAsync(metadata, credentials, directory);
        }
    }

    private static async Task CaptureAsync<T>(StringBuilder transcript, List<string> failures, string scenario, Func<Task<T>> operation)
    {
        try
        {
            var result = await operation();
            transcript.AppendLine($"[{scenario}] returned {Serialize(result)}");
        }
        catch (Exception exception)
        {
            transcript.AppendLine($"[{scenario}] {Describe(exception)}");
            // A scenario that is expected to fail must raise an exception; success is also recorded and scanned above.
        }
    }

    // ---------------------------------------------------------------- MCP over stdio

    private static async Task VerifyProtocolAsync(List<string> failures)
    {
        var canary = NewCanary();
        var directory = NewDirectory("Protocol");
        var vaultPath = Path.Combine(directory, "vault.json");
        var metadata = new MetadataStore(vaultPath);
        var credentials = new WindowsCredentialStore();
        var transcript = new StringBuilder();
        var serverLog = new StringBuilder();
        var variable = "KEYMAN_LEAK_TEST_" + Guid.NewGuid().ToString("N");
        var oversizeVariable = variable + "_OVERSIZE";

        var publishedServer = Environment.GetEnvironmentVariable("KEYMAN_MCP_TEST_SERVER");
        try
        {
            await using var client = await McpClient.CreateAsync(new StdioClientTransport(new StdioClientTransportOptions
            {
                Name = "KeyMan MCP leak contract",
                Command = publishedServer ?? "dotnet",
                Arguments = publishedServer is null
                    ? new[] { Path.Combine(AppContext.BaseDirectory, "key-man-mcp.dll") }
                    : Array.Empty<string>(),
                EnvironmentVariables = new Dictionary<string, string?>
                {
                    ["KEYMAN_VAULT_PATH"] = vaultPath,
                    [variable] = canary,
                    [oversizeVariable] = canary + new string('x', 1300)
                },
                StandardErrorLines = line => { lock (serverLog) { serverLog.AppendLine(line); } }
            }));

            // Tool metadata that models can read must not mention or carry secret values either.
            foreach (var tool in await client.ListToolsAsync())
            {
                transcript.AppendLine(tool.Name + " " + tool.Description + " " + tool.JsonSchema);
            }

            async Task CallAsync(string tool, Dictionary<string, object?> arguments)
            {
                try
                {
                    var result = await client.CallToolAsync(tool, arguments);
                    var text = string.Join(" ", result.Content.OfType<TextContentBlock>().Select(block => block.Text));
                    transcript.AppendLine($"{tool} isError={result.IsError} {text} {result.StructuredContent}");
                }
                catch (Exception exception)
                {
                    transcript.AppendLine($"{tool} raised {Describe(exception)}");
                }
            }

            await CallAsync("keyman_register_from_environment", new() { ["name"] = "Protocol leak", ["variable"] = variable, ["service"] = "LeakService", ["environment"] = "Test" });
            await CallAsync("keyman_list", new());
            await CallAsync("keyman_list", new() { ["query"] = "Protocol" });
            await CallAsync("keyman_register_from_environment", new() { ["name"] = "Protocol leak", ["variable"] = variable, ["service"] = "LeakService", ["environment"] = "Test" });
            await CallAsync("keyman_register_from_environment", new() { ["name"] = "Protocol leak", ["variable"] = "KEYMAN_LEAK_TEST_MISSING" });
            await CallAsync("keyman_register_from_environment", new() { ["name"] = "Protocol oversize", ["variable"] = oversizeVariable });
            await CallAsync("keyman_register_from_environment", new() { ["name"] = "Protocol bad date", ["variable"] = variable, ["expiresOn"] = "nope" });
            await CallAsync("keyman_remove", new() { ["name"] = "No such entry" });
            await CallAsync("keyman_remove", new() { ["name"] = "Protocol leak", ["service"] = "LeakService", ["environment"] = "Test" });
            // keyman_copy is not called here: the server process uses the real Windows clipboard.

            var vaultText = File.Exists(vaultPath) ? await File.ReadAllTextAsync(vaultPath) : string.Empty;
            AssertNoLeak(failures, "MCP protocol tool results, errors and tool descriptions", transcript.ToString(), canary);
            AssertNoLeak(failures, "MCP server stderr log", serverLog.ToString(), canary);
            AssertNoLeak(failures, "metadata file written by the MCP server", vaultText, canary);
        }
        finally
        {
            await CleanupAsync(metadata, credentials, directory);
        }
    }

    // ---------------------------------------------------------------- CLI

    private static async Task VerifyCliAsync(List<string> failures)
    {
        var cli = FindCli();
        if (cli is null)
        {
            failures.Add("Build the CLI before running the leak contract or set KEYMAN_CLI_TEST_EXE.");
            return;
        }

        var canary = NewCanary();
        var directory = NewDirectory("Cli");
        var vaultPath = Path.Combine(directory, "vault.json");
        var metadata = new MetadataStore(vaultPath);
        var credentials = new WindowsCredentialStore();
        var transcript = new StringBuilder();

        async Task<CliResult> RunAsync(string? stdin, params string[] arguments)
        {
            var result = await RunCliAsync(cli, vaultPath, stdin, arguments);
            transcript.AppendLine(result.Output);
            return result;
        }

        try
        {
            // Help text defines the command surface; every command must carry an access classification.
            var help = await RunAsync(null, "--help");
            var commands = help.Output.Split('\n')
                .Select(line => line.Trim())
                .Where(line => line.StartsWith("keyman ", StringComparison.Ordinal))
                .Select(line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1])
                .ToHashSet(StringComparer.Ordinal);
            Check(failures, commands.SetEquals(CliCommandAccessModel.Keys),
                "CLI command set changed (" + string.Join(", ", commands.Order()) + "). Classify the new command in CliCommandAccessModel.");

            // Keep caller-supplied arguments out of the captured process output.
            var inline = await RunAsync(null, "register", "Inline fixture", canary, "--service", "Test");
            Check(failures, inline.ExitCode == 0, "CLI inline registration failed.");
            var inlineGet = await RunCliAsync(cli, vaultPath, null, "get", "Inline fixture", "--service", "Test");
            Check(failures, inlineGet.ExitCode == 0 && inlineGet.StandardOutput == canary, "CLI inline registration did not round trip.");
            AssertNoLeak(failures, "CLI inline get stderr", inlineGet.StandardError, canary);
            AssertNoLeak(failures, "CLI inline metadata", await File.ReadAllTextAsync(vaultPath), canary);
            await RunAsync(null, "remove", "Inline fixture", "--yes");

            foreach (var misplaced in new[] { canary, "--" + canary })
            {
                var rejected = await RunAsync(null, "register", "Invalid fixture", "--service", "Test", misplaced);
                Check(failures, rejected.ExitCode == 2 && rejected.StandardError.Length > 0,
                    "Misplaced inline input must produce a usage error.");
                AssertNoLeak(failures, "CLI misplaced inline input", rejected.Output, canary);
            }
            Check(failures, (await metadata.LoadAsync()).Count == 0, "Invalid registration changed the vault.");

            var register = await RunAsync(canary, "register", "Cli leak", "--stdin", "--service", "LeakService", "--environment", "Test", "--notes", "non-secret note");
            Check(failures, register.ExitCode == 0, "CLI register did not succeed.");
            await RunAsync(null, "list");
            await RunAsync(null, "list", "Cli");
            await RunAsync(null, "list", "--json");
            await RunAsync(canary, "register", "Cli leak", "--stdin", "--service", "LeakService", "--environment", "Test");
            await RunAsync(canary, "register", "Cli leak", "--stdin", "--service", "LeakService", "--environment", "Test", "--skip-existing");
            await RunAsync(canary, "register", "Cli bad date", "--stdin", "--expires", "nope");
            await RunAsync(canary, "register", "Cli bad option", "--stdin", "--no-such-option");
            await RunAsync(canary + new string('x', 1300), "register", "Cli oversize", "--stdin");
            await RunAsync(null, "get", "No such entry");
            await RunAsync(null, "remove", "No such entry", "--yes");
            var badCommand = await RunAsync(null, canary);
            Check(failures, badCommand.ExitCode == 2 && badCommand.StandardError.Length > 0,
                "An unknown command must produce a usage error.");
            AssertNoLeak(failures, "CLI unknown command", badCommand.Output, canary.ToLowerInvariant());
            await RunAsync(canary, "register", "Cli ambiguous", "--stdin", "--service", "A");
            await RunAsync(canary, "register", "Cli ambiguous", "--stdin", "--service", "B");
            await RunAsync(null, "remove", "Cli ambiguous", "--yes");
            await RunAsync(null, "remove", "Cli ambiguous", "--service", "A", "--yes");
            await RunAsync(null, "remove", "Cli ambiguous", "--service", "B", "--yes");

            // Commands that are not allowed to return the secret.
            var nonSecret = transcript.ToString();
            AssertNoLeak(failures, "CLI output of register/list/remove and error paths", nonSecret, canary);

            // "get" is the one command designed to return the secret; verify it is explicit and exact.
            var get = await RunCliAsync(cli, vaultPath, null, "get", "Cli leak", "--service", "LeakService", "--environment", "Test");
            Check(failures, get.ExitCode == 0 && get.StandardOutput == canary,
                "CLI get is the designated secret-returning command and must print exactly the secret on stdout.");
            AssertNoLeak(failures, "CLI get stderr", get.StandardError, canary);

            await RunAsync(null, "remove", "Cli leak", "--service", "LeakService", "--environment", "Test", "--yes");
            var vaultText = File.Exists(vaultPath) ? await File.ReadAllTextAsync(vaultPath) : string.Empty;
            AssertNoLeak(failures, "metadata file written by the CLI", vaultText, canary);
            AssertNoLeak(failures, "CLI transcript after removal", transcript.ToString(), canary);
            // "copy" is not executed: it writes to the real Windows clipboard.
        }
        finally
        {
            await CleanupAsync(metadata, credentials, directory);
        }
    }

    private static string? FindCli()
    {
        var configured = Environment.GetEnvironmentVariable("KEYMAN_CLI_TEST_EXE");
        if (!string.IsNullOrEmpty(configured))
        {
            return File.Exists(configured) ? configured : null;
        }

        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, "src", "KeyMan.Cli", "bin", configuration, "net10.0-windows", "keyman.exe");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private static async Task<CliResult> RunCliAsync(string cli, string vaultPath, string? stdin, params string[] arguments)
    {
        var startInfo = new ProcessStartInfo(cli)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false)
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        startInfo.Environment["KEYMAN_VAULT_PATH"] = vaultPath;
        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start the CLI.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        try
        {
            if (stdin is not null)
            {
                await process.StandardInput.WriteAsync(stdin);
            }

            process.StandardInput.Close();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            await process.WaitForExitAsync(timeout.Token);
            return new CliResult(process.ExitCode, await output, await error);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
    }

    // ---------------------------------------------------------------- helpers

    private static string NewCanary() => CanaryPrefix + Guid.NewGuid().ToString("N");

    private static string NewDirectory(string name)
    {
        var directory = Path.Combine(Path.GetTempPath(), "KeyMan.LeakContract", name, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static async Task CleanupAsync(MetadataStore metadata, WindowsCredentialStore credentials, string directory)
    {
        try
        {
            foreach (var entry in await metadata.LoadAsync())
            {
                credentials.Delete(entry.Id);
            }
        }
        catch (Exception)
        {
            // The vault may be corrupt or missing after a failed scenario; the directory is removed regardless.
        }

        if (Directory.Exists(directory))
        {
            foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(directory, true);
        }
    }

    private static string ReadAllText(string directory) =>
        string.Join(Environment.NewLine, Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
            .Where(path => !path.EndsWith(".lock", StringComparison.Ordinal))
            .Select(path => File.ReadAllText(path)));

    private static string Serialize(object? value) => JsonSerializer.Serialize(value);

    private static string Describe(Exception exception)
    {
        var builder = new StringBuilder(exception.ToString());
        foreach (var key in exception.Data.Keys)
        {
            builder.Append(' ').Append(key).Append('=').Append(exception.Data[key]);
        }

        return builder.ToString();
    }

    private static IEnumerable<string> Needles(string canary)
    {
        yield return canary;
        yield return Convert.ToBase64String(Encoding.UTF8.GetBytes(canary));
        yield return Convert.ToBase64String(Encoding.Unicode.GetBytes(canary));
        yield return Uri.EscapeDataString(canary);
    }

    private static void AssertNoLeak(List<string> failures, string surface, string text, params string[] canaries)
    {
        if (canaries.SelectMany(Needles).Any(needle => text.Contains(needle, StringComparison.Ordinal)))
        {
            failures.Add($"SECRET LEAK in {surface}: the canary value appeared in the output.");
        }
    }

    private static string Scrub(string text) => text.Replace(CanaryPrefix, "<canary-prefix>", StringComparison.Ordinal);

    private static void Check(List<string> failures, bool condition, string message)
    {
        if (!condition)
        {
            failures.Add(message);
        }
    }

    private sealed record CliResult(int ExitCode, string StandardOutput, string StandardError)
    {
        public string Output => StandardOutput + StandardError;
    }
}
