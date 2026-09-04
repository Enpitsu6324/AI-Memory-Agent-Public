namespace AIMemoryAgent.Adapters.OpenAI.Local;

public sealed class DoctorService
{
    private readonly CodexHomeDiscovery _discovery = new();
    private readonly SourceInventoryReader _inventory = new();
    private readonly StreamingJsonlProbe _probe = new();
    private readonly SourceIntegrityVerifier _integrity = new();
    private readonly RuntimeVersionProbe _runtime = new();

    public DoctorReport Run(string? explicitHome = null, bool verifyReadOnly = false, int maximumLineBytes = StreamingJsonlProbe.DefaultMaximumLineBytes)
    {
        var home = _discovery.Discover(explicitHome);
        var beforeInventory = _inventory.Read(home);
        var snapshot = verifyReadOnly ? _integrity.Capture(beforeInventory.AllFiles) : null;
        var rollouts = beforeInventory.ActiveRollouts.Concat(beforeInventory.ArchivedRollouts);
        var probe = _probe.ProbeAll(rollouts, maximumLineBytes);
        IntegrityReport? integrity = null;

        if (snapshot is not null)
        {
            var afterInventory = _inventory.Read(home);
            integrity = _integrity.Compare(snapshot, afterInventory.AllFiles);
        }

        var findings = new List<string>();
        if (!Directory.Exists(home.ResolvedPath)) findings.Add("source-home-missing");
        if (probe.FilesScanned == 0) findings.Add("no-rollouts-discovered");
        if (probe.MalformedLines > 0) findings.Add("malformed-complete-lines-observed");
        if (probe.OversizedLines > 0) findings.Add("oversized-lines-skipped-safely");
        if (probe.FilesWithPartialEof > 0) findings.Add("partial-eof-pending");
        if (integrity is { Passed: false }) findings.Add("source-changed-during-probe");

        var health = !Directory.Exists(home.ResolvedPath) || probe.FilesScanned == 0
            ? "ORANGE"
            : integrity is { Passed: false } || probe.VisibleUserMessages == 0 || probe.VisibleAssistantMessages == 0
                ? "YELLOW"
                : "GREEN";

        return new DoctorReport(beforeInventory, probe, _runtime.Read(), integrity, health, findings);
    }
}
