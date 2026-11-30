using System;
using System.Runtime.InteropServices;

namespace BattCtl.App.Services;

// Read-only view of the active power plan's critical-battery action (AC).
// Windows may hibernate or shut down at its critical battery level even while
// plugged in, which interrupts a firmware calibration discharge before the
// recharge. The app never changes power policy: this only reads the current
// setting so the start confirmation can warn the user. Every failure is
// non-fatal and returns null; the warning is then simply not shown.
public static class PowerPolicy
{
    private static readonly Guid SubBattery = new("e73a048d-bf27-4f12-9731-8b2076e8891f");
    private static readonly Guid BatActionCrit = new("637ea02f-bbcb-4015-8e2c-a1c7b9c0b546");

    // Both APIs return a WIN32_ERROR DWORD: 0 means success, nonzero is an
    // error. Declaring them as BOOL would invert every result.
    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerGetActiveScheme(IntPtr userRootPowerKey, out IntPtr activePolicyGuid);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerReadACValueIndex(
        IntPtr rootPowerKey,
        ref Guid schemeGuid,
        ref Guid subgroupGuid,
        ref Guid settingGuid,
        out uint valueIndex);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr handle);

    // 0 Do nothing, 1 Sleep, 2 Hibernate, 3 Shut down; null when the read
    // fails for any reason. Read-only; never writes policy.
    public static uint? ReadAcCriticalBatteryAction()
    {
        try
        {
            if (PowerGetActiveScheme(IntPtr.Zero, out IntPtr schemeGuid) != 0 || schemeGuid == IntPtr.Zero)
            {
                return null;
            }

            try
            {
                // The API returned a pointer to the scheme GUID; unmarshal it
                // before PowerReadACValueIndex takes it by reference.
                var scheme = Marshal.PtrToStructure<Guid>(schemeGuid);
                var subgroup = SubBattery;
                var setting = BatActionCrit;
                if (PowerReadACValueIndex(
                        IntPtr.Zero, ref scheme, ref subgroup, ref setting, out uint value) != 0)
                {
                    return null;
                }

                return value;
            }
            finally
            {
                LocalFree(schemeGuid);
            }
        }
        catch
        {
            return null;
        }
    }
}
