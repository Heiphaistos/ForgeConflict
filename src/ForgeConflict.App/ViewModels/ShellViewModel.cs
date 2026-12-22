using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using ForgeConflict.Core.Collection;
using ForgeConflict.Core.Inventory;
using ForgeConflict.Core.Logging;
using ForgeConflict.Core.Monitoring;
using ForgeConflict.Core.Remediation;
using ForgeConflict.Core.Rules;
using ForgeConflict.Core.Safety;

namespace ForgeConflict.App.ViewModels;

/// <summary>
/// Etat partage par les pages : un seul scan alimente le tableau de bord,
/// l'inventaire et le journal.
/// </summary>
public sealed partial class ShellViewModel : ObservableObject
{
    private readonly ILog _log;

    [ObservableProperty]
    private bool _isScanning;

    [ObservableProperty]
    private SystemSnapshot? _snapshot;

    [ObservableProperty]
    private HealthLevel _overall = HealthLevel.Inconnu;

    [ObservableProperty]
    private string _report = "Aucune analyse effectuee. Lancez une analyse depuis le tableau de bord.";

    [ObservableProperty]
    private RuleReport? _rules;

    public ObservableCollection<SourceHealth> Sources { get; } = [];

    private LiveMonitor? _monitor;
    private readonly List<LiveEvent> _liveEvents = [];

    public IReadOnlyList<LiveEvent> LiveEvents => _liveEvents;

    public bool IsMonitoring => _monitor?.IsRunning ?? false;

    public event EventHandler<LiveEvent>? LiveEventObserved;

    public void StartMonitoring()
    {
        if (_monitor is not null) return;

        _monitor = new LiveMonitor(_log);
        _monitor.Observed += (sender, observed) =>
        {
            lock (_liveEvents)
            {
                _liveEvents.Insert(0, observed);
                while (_liveEvents.Count > 500) _liveEvents.RemoveAt(_liveEvents.Count - 1);
            }

            LiveEventObserved?.Invoke(sender, observed);
        };

        _monitor.Start();
    }

    public void StopMonitoring()
    {
        _monitor?.Stop();
        _monitor?.Dispose();
        _monitor = null;
    }

    public void ClearLiveEvents()
    {
        lock (_liveEvents) _liveEvents.Clear();
    }

    public ShellViewModel(ILog log)
    {
        ArgumentNullException.ThrowIfNull(log);
        _log = log;
    }

    /// <summary>
    /// Applique une correction apres accord explicite. Les deux demandes de
    /// confirmation viennent de l'interface : ce modele n'en fabrique aucune, pour
    /// qu'aucun chemin de code ne puisse appliquer une correction en silence.
    /// </summary>
    public async Task<RemediationResult> ApplyAsync(
        IRemediation remediation,
        SystemSnapshot snapshot,
        Func<IReadOnlyList<ChangeRecord>, Task<bool>> confirm,
        Func<Task<bool>> confirmDisplay)
    {
        ArgumentNullException.ThrowIfNull(remediation);
        ArgumentNullException.ThrowIfNull(snapshot);

        string journal;
        try { journal = AppPaths.JournalDirectory; }
        catch (System.IO.IOException ex)
        {
            _log.Write(LogLevel.Error, "journal indisponible : " + ex.Message);
            return new RemediationResult(RemediationOutcome.Echouee, "Correction impossible : " + ex.Message);
        }

        var service = new RemediationService(
            new FileTransactionStore(journal),
            RemediationService.BuildApplier(_log),
            _log,
            new SystemRestorePoint(_log));

        var result = await service.ApplyAsync(remediation, snapshot, confirm, confirmDisplay);
        _log.Write(LogLevel.Info, $"correction « {remediation.Title} » : {result.Outcome}");

        return result;
    }

    public async Task ScanAsync()
    {
        if (IsScanning) return;

        IsScanning = true;
        try
        {
            var scanner = new InventoryScanner(new IsolatedRunner(_log));
            var snapshot = await scanner.ScanAsync().ConfigureAwait(true);

            Snapshot = snapshot;
            Report = SnapshotReport.Render(snapshot);

            Sources.Clear();
            foreach (var fragment in snapshot.AllFragments)
            {
                Sources.Add(SourceHealth.FromFragment(fragment));
            }

            Overall = SourceHealth.Overall(Sources.Select(s => s.Level).ToList());

            // Les regles sont evaluees dans la foulee : elles lisent l'instantane
            // deja en memoire, sans reinterroger la machine.
            Rules = new RuleEngine(_log).Evaluate(snapshot);

            _log.Write(LogLevel.Info,
                $"analyse terminee, etat global {Overall}, {snapshot.UnusableSources.Count} source(s) indisponible(s), " +
                $"{Rules.Problems.Count} probleme(s) detecte(s)");
        }
        finally
        {
            IsScanning = false;
        }
    }
}
