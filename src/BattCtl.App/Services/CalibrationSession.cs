using System;

namespace BattCtl.App.Services;

// Phases are inferred from live battery readings only. There is no firmware
// progress query, so the phase is always best effort: a gap (sleep, AC loss,
// missed reads) breaks the chain, and only a complete, gap-free observed
// sequence may ever produce FullAfterDischarge. Nothing here claims a capacity
// improvement or a verified completion — FullAfterDischarge means only that the
// app watched the cycle reach 100% after a discharge.
//
// In-memory only (no file): evidence that survives an app restart would be
// evidence with an unobserved gap. UI-thread only, like the monitor that feeds
// it, so there is no locking.
public sealed class CalibrationSession
{
    private bool _active;
    private bool _startedLocally;

    // A full-cycle claim needs an unbroken observed chain. Begin(true) opens
    // the window; ResetEvidence or Begin(false) closes it permanently for the
    // rest of the session, because a chain with a gap proves nothing.
    private bool _fullCycleAllowed;

    private bool _sawDischarge;
    private bool _sawLow;
    private bool _sawRecharge;
    private bool _fullAfterDischarge;

    public enum Phase
    {
        Unknown,
        ChargingToFull,
        Discharging,
        Recharging,
        FullAfterDischarge,
    }

    public bool Active => _active;
    public bool StartedLocally => _startedLocally;
    public Phase CurrentPhase { get; private set; } = Phase.Unknown;

    public bool SawDischarge => _sawDischarge;
    public bool SawLow => _sawLow;
    public bool SawRecharge => _sawRecharge;

    // The cycle reached 100% after an observed low + recharge in this session.
    // Not a completion claim: firmware calibration can still be on.
    public bool FullAfterDischarge => _fullAfterDischarge;

    // What the copy may claim: the full flag only ever becomes true while the
    // claim is allowed, so this matches FullAfterDischarge, but the intent is
    // separate — the gate, not the observation.
    public bool CanClaimFullCycle => _fullAfterDischarge && _fullCycleAllowed;

    // startedLocally false when the cycle was already running at app launch:
    // the charge-to-full phase happened outside this session, so the full-cycle
    // claim is closed from the start.
    public void Begin(bool startedLocally)
    {
        _active = true;
        _startedLocally = startedLocally;
        _fullCycleAllowed = startedLocally;
        _sawDischarge = false;
        _sawLow = false;
        _sawRecharge = false;
        _fullAfterDischarge = false;
        CurrentPhase = Phase.Unknown;
    }

    public void Observe(int? percent, BatteryState state, bool? powerOnline)
    {
        if (!_active)
        {
            return;
        }

        // Off AC, the cycle is interrupted (the worker stops it); the observed
        // chain is broken either way, so the evidence is thrown out.
        if (powerOnline == false)
        {
            ResetEvidence();
            return;
        }

        // Unknown AC state or a partial read advances nothing: a null must
        // never be read as either online or offline.
        if (powerOnline != true || percent is null || state == BatteryState.Unknown)
        {
            return;
        }

        // Full-cycle completion first, so a 100% NotCharging after the whole
        // chain does not get relabelled ChargingToFull by the later branches.
        if (state == BatteryState.NotCharging && percent == 100 &&
            _sawLow && _sawRecharge && _fullCycleAllowed)
        {
            _fullAfterDischarge = true;
            CurrentPhase = Phase.FullAfterDischarge;
            return;
        }

        if (state == BatteryState.Discharging)
        {
            _sawDischarge = true;
            // A new discharge starts a fresh chain: the previous recharge no
            // longer counts, but the low point stays reached.
            _sawRecharge = false;
            if (percent <= 10)
            {
                _sawLow = true;
            }

            CurrentPhase = Phase.Discharging;
            return;
        }

        if (state == BatteryState.Charging)
        {
            if (_sawDischarge)
            {
                // Evidence only counts a recharge that started from the low
                // point; the phase still shows the recharge step either way.
                if (_sawLow)
                {
                    _sawRecharge = true;
                }

                CurrentPhase = Phase.Recharging;
            }
            else
            {
                CurrentPhase = Phase.ChargingToFull;
            }

            return;
        }

        // NotCharging at 100%: a full idle pack. The claimable chain was
        // handled above; anything else maps to the charge step so the UI
        // never says "Recharging" on a pack that is already full and idle.
        if (state == BatteryState.NotCharging && percent == 100)
        {
            CurrentPhase = Phase.ChargingToFull;
        }
    }

    // Sleep/resume, AC loss, an off->on transition: the observed chain is no
    // longer gap free. Clears the flags and, permanently, the right to claim a
    // full cycle; later reads may still infer where the cycle is now.
    public void ResetEvidence()
    {
        _sawDischarge = false;
        _sawLow = false;
        _sawRecharge = false;
        _fullAfterDischarge = false;
        _fullCycleAllowed = false;
        CurrentPhase = Phase.Unknown;
    }

    public void End()
    {
        _active = false;
        _startedLocally = false;
        _sawDischarge = false;
        _sawLow = false;
        _sawRecharge = false;
        _fullAfterDischarge = false;
        _fullCycleAllowed = false;
        CurrentPhase = Phase.Unknown;
    }
}
