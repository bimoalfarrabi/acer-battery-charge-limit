using System;
using System.Runtime.InteropServices;

namespace BattCtl.App.Services;

// Keeps the machine awake with SystemRequired while a firmware calibration
// runs: the cycle is hours long and a sleep in the middle leaves it half done.
// Deliberately no DisplayRequired request (the screen may turn off) and no
// power-policy changes — this only delays automatic sleep, it never overrides
// a lid close, a user-initiated sleep, or critical battery action.
public sealed class PowerRequest : IDisposable
{
    private const string ReasonText = "Battery calibration is running";

    private const uint ContextVersion = 0;
    private const uint ContextSimpleString = 1;

    private const int InvalidHandleValue = -1;

    // P/Invoke returns false and SetLastError carries the reason; without
    // SetLastError = true the error code would be stale garbage.
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr PowerCreateRequest(ref POWER_REQUEST_CONTEXT context);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PowerSetRequest(IntPtr handle, POWER_REQUEST_TYPE requestType);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PowerClearRequest(IntPtr handle, POWER_REQUEST_TYPE requestType);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    // PowerCreateRequest copies the context into the request object at create
    // time, so the string does not have to outlive the call — the pin is kept
    // for the request's lifetime anyway, as the design requires.
    [StructLayout(LayoutKind.Sequential)]
    private struct POWER_REQUEST_CONTEXT
    {
        public uint Version;
        public uint Flags;

        // Union tail: SimpleReasonString (LPCWSTR) overlaps DetailedReason.
        // Natural packing puts the 8-byte pointer at offset 8 on x64.
        public IntPtr SimpleReasonString;
    }

    // Only the classic three are declared; anything newer is never sent.
    private enum POWER_REQUEST_TYPE
    {
        DisplayRequired = 0,
        SystemRequired = 1,
        AwaymodeRequired = 2,
    }

    private GCHandle _reasonPin;
    private IntPtr _handle;
    private bool _raised;
    private bool _disposed;

    // Non-Win32 sentinel for the managed-exception path; 0 means the last
    // API call succeeded, so this must never collide with a real code.
    private const int ManagedFailureSentinel = -1;

    // The Win32 error from the most recent failed call, for diagnostics only.
    public int LastWin32Error { get; private set; }

    // True when a SystemRequired request is currently set. Idempotent: calling
    // Acquire again while held succeeds without touching the APIs, so a resume
    // path can "reacquire" unconditionally.
    public bool Acquire()
    {
        if (_raised)
        {
            return true;
        }

        if (_disposed)
        {
            return false;
        }

        LastWin32Error = 0;
        try
        {
            if (!_reasonPin.IsAllocated)
            {
                _reasonPin = GCHandle.Alloc(ReasonText, GCHandleType.Pinned);
            }

            if (_handle == IntPtr.Zero)
            {
                var context = new POWER_REQUEST_CONTEXT
                {
                    Version = ContextVersion,
                    Flags = ContextSimpleString,
                    SimpleReasonString = _reasonPin.AddrOfPinnedObject(),
                };
                _handle = PowerCreateRequest(ref context);
            }

            if (_handle == IntPtr.Zero || _handle == new IntPtr(InvalidHandleValue))
            {
                LastWin32Error = Marshal.GetLastWin32Error();
                _handle = IntPtr.Zero;
                Release();
                return false;
            }

            if (!PowerSetRequest(_handle, POWER_REQUEST_TYPE.SystemRequired))
            {
                LastWin32Error = Marshal.GetLastWin32Error();
                Release();
                return false;
            }

            _raised = true;
            return true;
        }
        catch
        {
            // A failed system request must never take the caller down.
            LastWin32Error = ManagedFailureSentinel;
            Release();
            return false;
        }
    }

    // Idempotent and never throws: teardown paths (stop, quit, dispose, AC
    // loss) all funnel here and must not fail on a double release.
    public void Release()
    {
        try
        {
            if (_raised && _handle != IntPtr.Zero)
            {
                PowerClearRequest(_handle, POWER_REQUEST_TYPE.SystemRequired);
            }
        }
        catch
        {
        }

        _raised = false;
        try
        {
            if (_handle != IntPtr.Zero)
            {
                CloseHandle(_handle);
            }
        }
        catch
        {
        }

        _handle = IntPtr.Zero;
        if (_reasonPin.IsAllocated)
        {
            _reasonPin.Free();
        }
    }

    public void Dispose()
    {
        _disposed = true;
        Release();
    }
}
