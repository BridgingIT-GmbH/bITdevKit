// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

/// <summary>Specifies which automatic work a hosted worker submits.</summary>
/// <example><code>options.Schedule = BackgroundWorkerSchedule.StartupOnly;</code></example>
public enum BackgroundWorkerSchedule
{
    /// <summary>Submits no automatic work.</summary>
    None,

    /// <summary>Runs a startup procedure after the host has started.</summary>
    StartupOnly,

    /// <summary>Runs the iteration on a fixed delay after each completion.</summary>
    Periodic,
}
