using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace BattCtl.App.Services;

public sealed class BattCtlClient
{
    private const string MailboxPath = @"C:\ProgramData\battctl\mailbox";
    private const string TaskName = "BattCtl";
    private const string RecoveryTaskName = "BattCtlRecovery";

    // Shared with the PowerShell CLI (battctl.ps1). The mailbox is a single
    // request/result slot and the task is registered with -MultipleInstances
    // IgnoreNew, so two overlapping callers make one wait out the full timeout.
    // Measured: 3/15 concurrent CLI calls timed out while the app was refreshing
    // every 5 s,
    // 0/15 with it stopped. NOTE: mutual exclusion is NOT the fix — holding the
    // mailbox starves the other side (measured: 5/15 failed on "in progress").
    // The app instead defers to the CLI: it takes the mutex only for a moment as a
    // "is anyone else using the mailbox" probe, and backs off when it is held.
    private const string MailboxMutexName = @"Global\battctl-mailbox";
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan StabilityInterval = TimeSpan.FromMilliseconds(60);
    private static readonly UTF8Encoding Utf8WithoutBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly SemaphoreSlim _requestLock = new(1, 1);

    public async Task<Snapshot> GetSnapshotAsync(CancellationToken cancellationToken)
    {
        // The worker emits a usable, degraded snapshot on exit 1 (provider failure) and
        // exit 2 (no BatteryControl instance): battery telemetry is still readable
        // unprivileged, so discarding the payload would hide data the user needs.
        // Only a missing or unparseable payload is a real failure.
        var result = await ExecuteAsync("snapshot", cancellationToken, allowSnapshotDegraded: true).ConfigureAwait(false);
        if (result.PayloadLines.Count < 1)
        {
            throw new BattCtlException(BattCtlError.BadRequest, 4, "The worker returned no snapshot payload.");
        }

        try
        {
            return JsonSerializer.Deserialize<Snapshot>(result.PayloadLines[0])
                ?? throw new JsonException("The snapshot payload was JSON null.");
        }
        catch (JsonException exception)
        {
            var error = result.ExitCode == 1 ? BattCtlError.ProviderFailure : BattCtlError.BadRequest;
            throw new BattCtlException(error, result.ExitCode, "The worker returned an invalid snapshot.", exception);
        }
    }

    public async Task<BattCtlResult> SendCommandAsync(string command, CancellationToken cancellationToken)
    {
        if (!IsKnownCommand(command))
        {
            throw new ArgumentOutOfRangeException(nameof(command), command,
                "Command must be on, off, toggle, status, gpu:status, gpu:on, gpu:off, calibration:on, calibration:off, calibration:status, " +
                "gaming:status, gaming:mode:<quiet|default|extreme>, gaming:mode:<ac|dc>:<quiet|default|extreme>, " +
                "gaming:fan:<auto|max>, gaming:fan:<ac|dc>:<auto|max>, or gaming:fan:<ac|dc>:custom:<cpu>:<gpu>.");
        }

        var result = await ExecuteAsync(command, cancellationToken, allowSnapshotDegraded: false).ConfigureAwait(false);
        return new BattCtlResult(result.ExitCode, string.Join(Environment.NewLine, result.PayloadLines));
    }

    // Per-context gaming commands (gaming:mode:<ac|dc>:<mode>, the fan
    // equivalents) name the context the preference applies to. The
    // context-free forms stay on the whitelist for the CLI, but the UI
    // writes the explicit-context forms so a pending preference can never
    // land on whichever context happens to be active at send time.
    // Custom forms carry two validated percents (20..100); the rest are
    // exact literal matches.
    private static bool IsKnownCommand(string command)
    {
        if (command is "on" or "off" or "toggle" or "status" or "gpu:status" or "gpu:on" or "gpu:off"
            or "calibration:on" or "calibration:off" or "calibration:status"
            or "gaming:status" or "gaming:mode:quiet" or "gaming:mode:default" or "gaming:mode:extreme"
            or "gaming:fan:auto" or "gaming:fan:max"
            or "gaming:mode:ac:quiet" or "gaming:mode:ac:default" or "gaming:mode:ac:extreme"
            or "gaming:mode:dc:quiet" or "gaming:mode:dc:default" or "gaming:mode:dc:extreme"
            or "gaming:fan:ac:auto" or "gaming:fan:ac:max"
            or "gaming:fan:dc:auto" or "gaming:fan:dc:max")
        {
            return true;
        }

        const string customPrefix = "gaming:fan:";
        if (!command.StartsWith(customPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        var rest = command[customPrefix.Length..];
        // gaming:fan:<ac|dc>:custom:<cpu>:<gpu>
        if (rest is "ac:custom" or "dc:custom")
        {
            return false;
        }

        return IsCustomFanTail(rest);
    }

    private static bool IsCustomFanTail(string rest)
    {
        // Context-free legacy form: gaming:fan:custom:<cpu>:<gpu>.
        if (rest.StartsWith("custom:", StringComparison.Ordinal))
        {
            return IsValidCustomPair(rest["custom:".Length..]);
        }

        // Explicit-context form: gaming:fan:<ac|dc>:custom:<cpu>:<gpu>.
        foreach (var context in new[] { "ac", "dc" })
        {
            var prefix = context + ":custom:";
            if (rest.StartsWith(prefix, StringComparison.Ordinal))
            {
                return IsValidCustomPair(rest[prefix.Length..]);
            }
        }

        return false;
    }

    private static bool IsValidCustomPair(string tail)
    {
        var parts = tail.Split(':');
        return parts.Length == 2
            && int.TryParse(parts[0], out var cpu) && cpu is >= 20 and <= 100
            && int.TryParse(parts[1], out var gpu) && gpu is >= 20 and <= 100;
    }

    // Services & Startup management (docs/SERVICES-STARTUP-SPEC.md). The
    // commands are validated here and re-validated by the worker's own policy,
    // so a stale or spoofed UI cannot widen the surface.

    public Task<BattCtlResult> SetBattCtlTaskEnabledAsync(
        string taskName,
        bool enabled,
        CancellationToken cancellationToken)
    {
        var normalized = taskName switch
        {
            "BattCtl" => "BattCtl",
            "BattCtlHistory" => "BattCtlHistory",
            "BattCtlResume" => "BattCtlResume",
            _ => throw new ArgumentOutOfRangeException(nameof(taskName), taskName,
                "Task must be BattCtl, BattCtlHistory, or BattCtlResume."),
        };

        // A disabled BattCtl task cannot be triggered to process its own enable
        // command, so that one request goes through the hidden recovery task.
        // A disable triggers BattCtl and the current worker run publishes its
        // verified result before it exits.
        var triggerTask = normalized == "BattCtl" && enabled ? RecoveryTaskName : TaskName;
        return ExecuteManagementCommandAsync(
            $"task:{(enabled ? "enable" : "disable")}:{normalized}", triggerTask, cancellationToken);
    }

    public Task<BattCtlResult> SetServiceStartTypeAsync(
        string serviceName,
        ServiceStartType target,
        CancellationToken cancellationToken)
    {
        if (target is not (ServiceStartType.Automatic or ServiceStartType.Manual))
        {
            throw new ArgumentOutOfRangeException(nameof(target), target,
                "Only Automatic and Manual start types can be set.");
        }

        var targetWord = target == ServiceStartType.Automatic ? "auto" : "manual";
        return ExecuteManagementCommandAsync(
            $"service:{targetWord}:{Base64UrlEncode(serviceName)}", TaskName, cancellationToken);
    }

    private async Task<BattCtlResult> ExecuteManagementCommandAsync(
        string command, string triggerTaskName, CancellationToken cancellationToken)
    {
        var result = await ExecuteAsync(command, triggerTaskName, cancellationToken, allowSnapshotDegraded: false)
            .ConfigureAwait(false);
        return new BattCtlResult(result.ExitCode, string.Join(Environment.NewLine, result.PayloadLines));
    }

    // Unpadded Base64URL of the UTF-8 name (RFC 4648 section 5). The worker
    // decodes strictly and refuses padding.
    private static string Base64UrlEncode(string value)
    {
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(value))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private Task<WorkerResponse> ExecuteAsync(string command, CancellationToken cancellationToken, bool allowSnapshotDegraded)
    {
        return ExecuteAsync(command, TaskName, cancellationToken, allowSnapshotDegraded);
    }

    private async Task<WorkerResponse> ExecuteAsync(
        string command, string triggerTaskName, CancellationToken cancellationToken, bool allowSnapshotDegraded)
    {
        await _requestLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                // Never contend with another caller: the CLI is the primary
                // interface and the user is waiting on it. One cheap probe per
                // attempt, then back off instead of starving it.
                if (await IsMailboxBusyAsync(cancellationToken).ConfigureAwait(false))
                {
                    throw new BattCtlException(BattCtlError.MailboxBusy, 3, "Another battctl request is in progress.");
                }

                var response = await RunRequestAsync(command, triggerTaskName, cancellationToken).ConfigureAwait(false);
                if (response is not null)
                {
                    // Snapshot exit 1 and 2 both carry a valid degraded payload; parse it.
                    var degradedButUsable = allowSnapshotDegraded && response.ExitCode is 1 or 2;
                    if (response.ExitCode != 0 && !degradedButUsable)
                    {
                        throw CreateWorkerException(command, response.ExitCode, response.PayloadLines);
                    }

                    return response;
                }
            }

            throw new BattCtlException(BattCtlError.Timeout, 3, "The BattCtl task did not return a result within 20 seconds after retrying.");
        }
        finally
        {
            _requestLock.Release();
        }
    }

    // True when another process holds the mailbox mutex. A missing mutex means no
    // CLI has run yet, so there is nothing to defer to.
    private static async Task<bool> IsMailboxBusyAsync(CancellationToken cancellationToken)
    {
        Mutex? mutex;
        try
        {
            mutex = Mutex.OpenExisting(MailboxMutexName);
        }
        catch (WaitHandleCannotBeOpenedException)
        {
            return false;
        }

        using (mutex)
        {
            bool acquired;
            try
            {
                acquired = await Task.Run(() => mutex.WaitOne(ProbeTimeout), cancellationToken).ConfigureAwait(false);
            }
            catch (AbandonedMutexException)
            {
                // The previous owner died holding it; we were granted ownership.
                acquired = true;
            }

            if (acquired)
            {
                mutex.ReleaseMutex();
                return false;
            }

            return true;
        }
    }

    private static async Task<WorkerResponse?> RunRequestAsync(string command, string triggerTaskName, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(MailboxPath))
        {
            throw new BattCtlException(BattCtlError.NotInstalled, 4, $"BattCtl mailbox directory was not found: {MailboxPath}");
        }

        var requestPath = Path.Combine(MailboxPath, "request.txt");
        var resultPath = Path.Combine(MailboxPath, "result.txt");
        var nonce = Guid.NewGuid().ToString("N")[..16];

        try
        {
            await Task.Run(() => File.Delete(resultPath), cancellationToken).ConfigureAwait(false);
            await File.WriteAllTextAsync(requestPath, $"{nonce}|{command}", Utf8WithoutBom, cancellationToken).ConfigureAwait(false);
        }
        catch (DirectoryNotFoundException exception)
        {
            throw new BattCtlException(BattCtlError.NotInstalled, 4, "BattCtl mailbox directory is unavailable.", exception);
        }
        catch (UnauthorizedAccessException exception)
        {
            throw new BattCtlException(BattCtlError.NotInstalled, 4, "BattCtl mailbox is not accessible.", exception);
        }

        await StartScheduledTaskAsync(triggerTaskName, cancellationToken).ConfigureAwait(false);

        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < RequestTimeout)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var content = await File.ReadAllTextAsync(resultPath, cancellationToken).ConfigureAwait(false);
                var lines = content.Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.None);
                if (lines.Length > 0)
                {
                    var header = lines[0].Split('|', 2);
                    if (header.Length == 2 && StringComparer.Ordinal.Equals(header[0], nonce))
                    {
                        if (!int.TryParse(header[1], out var exitCode))
                        {
                            throw new BattCtlException(BattCtlError.BadRequest, 4, "The worker returned a malformed result header.");
                        }

                        var payload = lines.Skip(1).ToList();
                        while (payload.Count > 0 && payload[^1].Length == 0)
                        {
                            payload.RemoveAt(payload.Count - 1);
                        }

                        // The worker writes result.txt with File.WriteAllLines, which does not
                        // publish atomically: a reader can observe the matching header while the
                        // payload is still being flushed. Require the content to be unchanged
                        // across a short gap before trusting it.
                        await Task.Delay(StabilityInterval, cancellationToken).ConfigureAwait(false);
                        string confirm;
                        try
                        {
                            confirm = await File.ReadAllTextAsync(resultPath, cancellationToken).ConfigureAwait(false);
                        }
                        catch (FileNotFoundException)
                        {
                            await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
                            continue;
                        }

                        if (!StringComparer.Ordinal.Equals(confirm, content))
                        {
                            await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
                            continue;
                        }

                        return new WorkerResponse(exitCode, payload);
                    }
                }
            }
            catch (FileNotFoundException)
            {
                // The worker has not produced the result yet.
            }
            catch (DirectoryNotFoundException)
            {
                throw new BattCtlException(BattCtlError.NotInstalled, 4, "BattCtl mailbox directory disappeared while waiting for a result.");
            }

            await Task.Delay(PollInterval, cancellationToken).ConfigureAwait(false);
        }

        return null;
    }

    private static async Task StartScheduledTaskAsync(string taskName, CancellationToken cancellationToken)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };
        process.StartInfo.ArgumentList.Add("/run");
        process.StartInfo.ArgumentList.Add("/tn");
        process.StartInfo.ArgumentList.Add(taskName);

        try
        {
            if (!process.Start())
            {
                throw new BattCtlException(BattCtlError.TaskStartFailed, 4, "Could not start schtasks.exe.");
            }

            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (BattCtlException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            throw new BattCtlException(BattCtlError.TaskStartFailed, 4, $"Could not start the {taskName} scheduled task.", exception);
        }

        if (process.ExitCode != 0)
        {
            throw new BattCtlException(BattCtlError.TaskStartFailed, 4, $"schtasks.exe exited with code {process.ExitCode}.");
        }
    }

    private static BattCtlException CreateWorkerException(string command, int exitCode, IReadOnlyList<string> payloadLines)
    {
        var message = string.Join(Environment.NewLine, payloadLines);
        var error = exitCode switch
        {
            1 => BattCtlError.ProviderFailure,
            2 => BattCtlError.Unsupported,
            3 => BattCtlError.Timeout,
            4 => BattCtlError.BadRequest,
            // Exit 5 is a shared refusal-guard exit code: the worker denied the
            // write for a safety reason (GPU driving a display, NitroSense
            // interface busy or unsafe). The reason is distinguished by the
            // command sent, never by the exit code alone.
            5 => command.StartsWith("gaming:", StringComparison.Ordinal) ? BattCtlError.GamingRefused : BattCtlError.GpuRefused,
            // Refusal, not failure: the worker emits its own explanation (no
            // calibration bit, no battery, no charger, or a cycle already
            // blocking the request). The payload stays the message.
            6 => BattCtlError.CalibrationRefused,
            // Refusal, not failure: a management command named an unknown,
            // denied, protected, unsupported, or self-disable-unsafe task or
            // service, and no write was attempted. The REFUSED payload stays
            // the message.
            7 => BattCtlError.ManagementRefused,
            _ => BattCtlError.BadRequest
        };

        return new BattCtlException(error, exitCode, string.IsNullOrWhiteSpace(message) ? $"BattCtl worker failed with exit code {exitCode}." : message);
    }

    private sealed record WorkerResponse(int ExitCode, List<string> PayloadLines);
}

public sealed record BattCtlResult(int ExitCode, string Message);

public enum BattCtlError
{
    NotInstalled,
    TaskStartFailed,
    Timeout,
    Unsupported,
    ProviderFailure,
    BadRequest,
    GpuRefused,
    MailboxBusy,
    // Appended last so existing numeric values stay stable for consumers.
    CalibrationRefused,
    // Appended last for the same reason: the Services & Startup page's
    // management refusals (worker exit code 7).
    ManagementRefused,
    // Appended last: gaming:* commands refused by the worker's own safety
    // guard (exit code 5, same code GPU refusals use; distinguished by
    // command, see CreateWorkerException).
    GamingRefused
}

public sealed class BattCtlException : Exception
{
    public BattCtlException(BattCtlError error, int exitCode, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Error = error;
        ExitCode = exitCode;
    }

    public BattCtlError Error { get; }
    public int ExitCode { get; }
}
