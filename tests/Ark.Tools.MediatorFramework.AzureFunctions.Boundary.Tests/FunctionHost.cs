// Copyright (C) 2024 Ark Energy S.r.l. All rights reserved.
// Licensed under the MIT License. See LICENSE file for license information.

using System.Diagnostics;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading.Channels;

using Ark.Tools.Compliance;

namespace Ark.Tools.MediatorFramework.AzureFunctions.Boundary.Tests;

/// <summary>A function app that runs in Azure Functions Core Tools.</summary>
internal sealed partial class FunctionHost : IAsyncDisposable
{
    private static readonly TimeSpan _startupTimeout = TimeSpan.FromSeconds(60);
    [GeneratedRegex(
        "(?i)(authorization\\s*:\\s*|connectionstring\\s*[=:]\\s*)[^\\s,;]+",
        RegexOptions.CultureInvariant
            | RegexOptions.ExplicitCapture
            | RegexOptions.NonBacktracking)]
    private static partial Regex _secretPattern { get; }
    private readonly Process _process;
    private readonly StreamWriter _log;
    private readonly string _logPath;
    private readonly Channel<string> _logLines;
    private readonly Task _logPumpTask;

    private FunctionHost(
        Process process,
        StreamWriter log,
        string logPath,
        Channel<string> logLines,
        Task logPumpTask,
        [NotPersonalData("Test host base address is infrastructure metadata, not personal data.")]
        Uri baseAddress)
    {
        _process = process;
        _log = log;
        _logPath = logPath;
        _logLines = logLines;
        _logPumpTask = logPumpTask;
        BaseAddress = baseAddress;
    }

    [NotPersonalData("Test host base address is infrastructure metadata, not personal data.")]
    public Uri BaseAddress { get; }

    public static async Task<FunctionHost> StartAsync(
        string project,
        string? appDirectory,
        IReadOnlyDictionary<string, string> environment,
        bool waitUntilReady,
        CancellationToken cancellationToken)
    {
        appDirectory ??= _findFunctionAppDirectory(project);
        var port = _getAvailablePort();
        var logPath = Path.Join(Path.GetTempPath(), $"ark-azf-{Guid.NewGuid():N}.log");
        var log = new StreamWriter(logPath) { AutoFlush = true };
        var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = OperatingSystem.IsWindows() ? "cmd.exe" : "func",
                Arguments = OperatingSystem.IsWindows()
                    ? $"/d /c func.cmd start --port {port} --dotnet-isolated --verbose"
                    : $"start --port {port} --dotnet-isolated --verbose",
                WorkingDirectory = appDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            },
            EnableRaisingEvents = true,
        };
        process.StartInfo.Environment["AzureWebJobsScriptRoot"] = appDirectory;
        process.StartInfo.Environment["AzureWebJobsStorage"] = "UseDevelopmentStorage=true";
        foreach (var (name, value) in environment)
            process.StartInfo.Environment[name] = value;
        process.StartInfo.Environment["AzureFunctionsJobHost__Logging__Console__IsEnabled"] = "true";
        process.StartInfo.Environment["ASPNETCORE_ENVIRONMENT"] = "IntegrationTests";

        try
        {
            if (!process.Start())
                throw new InvalidOperationException("Azure Functions Core Tools did not start.");
        }
        catch (Exception exception)
        {
            process.Dispose();
            await log.DisposeAsync().ConfigureAwait(false);
            throw new InvalidOperationException("Failed to start Azure Functions Core Tools. Ensure `func` is installed and available on PATH.", exception);
        }

        var logLines = Channel.CreateUnbounded<string>();
#pragma warning disable CA2025
        var logPumpTask = _pumpLogsAsync(log, logLines.Reader, cancellationToken);
#pragma warning restore CA2025
        var host = new FunctionHost(
            process,
            log,
            logPath,
            logLines,
            logPumpTask,
            new Uri($"http://127.0.0.1:{port}/"));
        process.OutputDataReceived += (_, args) =>
        {
            if (args.Data is not null)
                logLines.Writer.TryWrite(args.Data);
        };
        process.ErrorDataReceived += (_, args) =>
        {
            if (args.Data is not null)
                logLines.Writer.TryWrite(args.Data);
        };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        try
        {
            if (waitUntilReady)
                await host._waitForReadinessAsync(cancellationToken).ConfigureAwait(false);
            return host;
        }
        catch
        {
            await host.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (!_process.HasExited)
            _process.Kill(entireProcessTree: true);

        _process.CancelOutputRead();
        _process.CancelErrorRead();
        await _process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        _logLines.Writer.TryComplete();
        await _logPumpTask.ConfigureAwait(false);
        await _log.DisposeAsync().ConfigureAwait(false);
        _process.Dispose();
    }

    private static async Task _pumpLogsAsync(
        StreamWriter log,
        ChannelReader<string> logLines,
        CancellationToken cancellationToken)
    {
        await foreach (var line in logLines.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            await log.WriteLineAsync(_secretPattern.Replace(line, "$1[REDACTED]"), cancellationToken).ConfigureAwait(false);
    }

    private async Task _waitForReadinessAsync(CancellationToken cancellationToken)
    {
        using var client = new HttpClient { BaseAddress = BaseAddress };
        var startupTimeoutTimestampDelta = (long)(_startupTimeout.TotalSeconds * Stopwatch.Frequency);
        var deadline = Stopwatch.GetTimestamp() + startupTimeoutTimestampDelta;
        while (Stopwatch.GetTimestamp() < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_process.HasExited)
                throw new InvalidOperationException(
                    $"Azure Functions host exited with code {_process.ExitCode}. Log: {_logPath}");
            try
            {
                using var response = await client.GetAsync(
                    new Uri("healthCheck", UriKind.Relative),
                    cancellationToken).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.OK)
                    return;
            }
            catch (HttpRequestException)
            {
                // Host not listening yet: keep polling until the deadline
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken).ConfigureAwait(false);
        }

        throw new TimeoutException($"Azure Functions health endpoint was not ready within {_startupTimeout}.");
    }

    private static string _findFunctionAppDirectory(string project)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Join(
                directory.FullName,
                "tests",
                project,
                "bin/Debug/net10.0");
            if (File.Exists(Path.Join(candidate, "host.json")))
                return candidate;
            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException(
            "Set ARK_AZF_FUNCTION_APP_DIR to the built Azure Functions sample directory.");
    }

    private static int _getAvailablePort()
    {
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
