namespace CBDesktopAgent.Core.Models;

public enum AgentVisualState
{
    Idle,
    Listening,     // Green
    Thinking,      // Blue
    Acting,        // Blue
    WaitingUser,   // Yellow (Permission / Takeover / UAC pause)
    ErrorOrStopped // Red
}

public enum MouseSpeedMode
{
    Fast,
    Natural,
    Instant
}

public enum ModelTier
{
    LocalFastPath,
    RealtimeMini,
    DecisionsLuna,
    LunaMedium,
    TerraMedium
}

public enum RoutingPath
{
    PathA_LocalFast,
    PathB_ChatOrScreenQa,
    PathC_RoutineLuna,
    PathD_ComplexTerra,
    PathE_DecisionsClassified,
    PathF_TextDirect
}

public enum ActionRiskLevel
{
    SafeAuto,
    RequiresConfirmation,
    Blocked,
    BlockedPromptInjection
}

public enum ActionExecutionLayer
{
    UiAutomation,
    VisualComputerUse,
    NativeSendInput,
    LocalSystemCommand
}

public enum AudioSourceKind
{
    Microphone,
    SystemLoopback
}

public enum InputOrigin
{
    Voice,
    Text,
    SystemAudioContext
}

public enum VoiceEngineMode
{
    TranscribeStt, // Recommended: gpt-transcribe ($0.0045/min) + direct Router/Luna/Terra
    RealtimeMini   // Optional: gpt-realtime-2.1-mini persistent WebSocket (text-only output)
}

public enum TaskOutcome
{
    Completed,
    Partial,
    Failed,
    Cancelled,
    Unverified
}

public enum ElevationBoundaryKind
{
    None,
    OsSecurityConsentOrSecureDesktop,
    ElevatedDesktopApp,
    AccessDeniedUnverified
}

public enum OsApprovalWaitOutcome
{
    ApprovedAndReady,
    DeniedOrCancelled,
    StillBlocked,
    TimedOut,
    AbortedByUser
}
