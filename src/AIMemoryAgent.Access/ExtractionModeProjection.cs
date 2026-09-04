namespace AIMemoryAgent.Access;

/// <summary>
/// Projects the user-selected extraction mode from the authoritative control view.
/// Auto-cycle telemetry is deliberately not an input to this projection.
/// </summary>
public static class ExtractionModeProjection
{
    public static string UserModeZhCn(ExtractionControlView control) =>
        control.IsPaused ? "已暂停整理" : "自动整理";
}
