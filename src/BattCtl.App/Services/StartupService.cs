using Microsoft.Win32;

namespace BattCtl.App.Services;

// Compatibility facade for the Settings page launch-at-login card. The Run
// value is never deleted: enable and disable write only the per-user
// StartupApproved overlay (the same mechanism Task Manager uses), so the
// change is reversible and the WindowsManagementService startup list and this
// card read the same effective state through the shared helpers below.
public sealed class StartupService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "BattCtl.App";

    internal const string ApprovalRunKeyPath =
        @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    internal const string ApprovalRun32KeyPath =
        @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run32";
    internal const string ApprovalStartupFolderKeyPath =
        @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder";

    public bool IsEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
        var value = key?.GetValue(ValueName) as string;
        if (string.IsNullOrWhiteSpace(value) ||
            !string.Equals(value.Trim().Trim('"'), Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // The effective state: the Run value alone is not enough, a
        // StartupApproved overlay saying disabled (or an unrecognized byte)
        // means Windows will not launch the entry.
        var approval = ReadApprovalValue(ApprovalRunKeyPath, ValueName);
        return InterpretApproval(approval) == StartupApprovalState.Enabled;
    }

    public void SetEnabled(bool enabled)
    {
        // Enable ensures the Run value points at the current executable and
        // flips the approval byte; disable only flips the approval byte. The
        // Run value itself is never deleted.
        using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
        if (key is null)
        {
            throw new InvalidOperationException("The HKCU Run key could not be opened.");
        }

        if (enabled)
        {
            var executablePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(executablePath))
            {
                throw new InvalidOperationException("The running executable path is unknown.");
            }

            var current = key.GetValue(ValueName) as string;
            if (!string.Equals(current?.Trim().Trim('"'), executablePath, StringComparison.OrdinalIgnoreCase))
            {
                key.SetValue(ValueName, $"\"{executablePath}\"", RegistryValueKind.String);
                var verify = key.GetValue(ValueName) as string;
                if (!string.Equals(verify?.Trim().Trim('"'), executablePath, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("The BattCtl.App Run value did not read back with the expected command.");
                }
            }
        }
        else if (key.GetValue(ValueName) is null)
        {
            // Nothing runs at login anyway; an approval overlay without a Run
            // value would only create a dangling entry.
            return;
        }

        WriteApprovalFirstByte(StartupSource.CurrentUserRun, ValueName, enabled);
    }

    // Source-to-approval-key mapping shared with WindowsManagementService. All
    // five sources approve through the current user's hive: HKLM Run entries
    // are disabled by writing the matching HKCU overlay, exactly like Task
    // Manager does, so no HKLM write is ever needed.
    internal static string GetApprovalKeyPath(StartupSource source) => source switch
    {
        StartupSource.CurrentUserRun or StartupSource.LocalMachineRun64 => ApprovalRunKeyPath,
        StartupSource.LocalMachineRun32 => ApprovalRun32KeyPath,
        StartupSource.CurrentUserStartupFolder or StartupSource.CommonStartupFolder => ApprovalStartupFolderKeyPath,
        _ => throw new ArgumentOutOfRangeException(nameof(source), source, "Unknown startup source."),
    };

    internal static byte[]? ReadApprovalValue(string approvalKeyPath, string valueName)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(approvalKeyPath, writable: false);
            return key?.GetValue(valueName) as byte[];
        }
        catch (Exception exception) when (exception is System.Security.SecurityException or IOException or ArgumentException)
        {
            return null;
        }
    }

    // Approval values are 12 bytes and the first byte decides. An absent value
    // means enabled; anything but 0x02/0x03/0x07 is unknown and read-only.
    internal static StartupApprovalState InterpretApproval(byte[]? value)
    {
        if (value is null || value.Length == 0)
        {
            return StartupApprovalState.Enabled;
        }
        if (value.Length != 12)
        {
            return StartupApprovalState.Unknown;
        }

        return value[0] switch
        {
            0x02 => StartupApprovalState.Enabled,
            0x03 => StartupApprovalState.Disabled,
            0x07 => StartupApprovalState.PolicyDisabled,
            _ => StartupApprovalState.Unknown,
        };
    }

    // Copy the old array (or start from 12 zero bytes when absent), set byte 0,
    // clear bytes 1-3, and preserve bytes 4-11, which carry Task Manager's
    // timestamp for the last disable.
    internal static byte[] ApplyApprovalChange(byte[]? current, bool enabled)
    {
        var next = new byte[12];
        if (current is { Length: 12 })
        {
            Array.Copy(current, 4, next, 4, 8);
        }

        next[0] = enabled ? (byte)0x02 : (byte)0x03;
        return next;
    }

    // The one registry write this feature performs itself: open or create only
    // the mapped HKCU StartupApproved key, write the new 12-byte value, verify
    // the first byte by reading the key again, and restore the original (or
    // delete the newly created overlay) when verification fails. Throws on
    // failure; never touches the originating Run value or startup-folder file.
    internal static void WriteApprovalFirstByte(StartupSource source, string valueName, bool enabled)
    {
        var approvalKeyPath = GetApprovalKeyPath(source);
        var expected = enabled ? (byte)0x02 : (byte)0x03;
        var existedBefore = false;
        var original = new byte[12];
        RegistryKey? key = null;
        try
        {
            key = Registry.CurrentUser.OpenSubKey(approvalKeyPath, writable: true)
                ?? Registry.CurrentUser.CreateSubKey(approvalKeyPath, writable: true);
            if (key is null)
            {
                throw new InvalidOperationException("The StartupApproved key could not be opened or created.");
            }

            if (key.GetValue(valueName) is byte[] current && current.Length == 12)
            {
                existedBefore = true;
                original = current;
            }

            key.SetValue(valueName, ApplyApprovalChange(existedBefore ? original : null, enabled),
                RegistryValueKind.Binary);

            var verify = key.GetValue(valueName) as byte[];
            if (verify is not { Length: 12 } || verify[0] != expected)
            {
                throw new InvalidOperationException("The StartupApproved value did not read back with the expected byte.");
            }
        }
        catch
        {
            // Rollback: restore the original bytes, or delete the overlay this
            // call created. A failed rollback is reported by rethrowing the
            // original failure; the caller refreshes from the operating system.
            try
            {
                using var rollback = Registry.CurrentUser.OpenSubKey(approvalKeyPath, writable: true);
                if (rollback is not null)
                {
                    if (existedBefore)
                    {
                        rollback.SetValue(valueName, original, RegistryValueKind.Binary);
                    }
                    else
                    {
                        rollback.DeleteValue(valueName, throwOnMissingValue: false);
                    }
                }
            }
            catch
            {
                // The original exception is the one that matters.
            }

            throw;
        }
        finally
        {
            key?.Dispose();
        }
    }
}
