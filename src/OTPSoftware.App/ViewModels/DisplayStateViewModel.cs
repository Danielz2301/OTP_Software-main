using OTPSoftware.Core.Display;
using OTPSoftware.Core.Interfaces;
using OTPSoftware.Core.Models;

namespace OTPSoftware.App.ViewModels;

/// <summary>
/// MVVM wrapper around <see cref="GuiDisplayState"/> exposing observable presentation collections
/// and summary counts with C# 14 <c>field</c>-backed property setters.
/// </summary>
public sealed class DisplayStateViewModel : ViewModelBase, IDisposable
{
    public DisplayStateViewModel(GuiDisplayState? state = null)
    {
        State = state ?? new GuiDisplayState();
        DisplayList = State.DisplayList;
        State.BeforeDisplayListReset += OnStateBeforeDisplayListReset;
        State.DisplayListReplaced += OnStateDisplayListReplaced;
    }

    private void OnStateBeforeDisplayListReset(object? sender, EventArgs e) =>
        BeforeDisplayListReset?.Invoke(this, e);

    private void OnStateDisplayListReplaced(object? sender, EventArgs e)
    {
        DisplayList = State.DisplayList;
        SyncSummaryProperties();
    }

    public void Dispose()
    {
        State.BeforeDisplayListReset -= OnStateBeforeDisplayListReset;
        State.DisplayListReplaced -= OnStateDisplayListReplaced;
    }

    public GuiDisplayState State { get; }

    public VirtualizingDisplayRowList DisplayList
    {
        get => field;
        private set
        {
            if (!ReferenceEquals(field, value))
            {
                field = value;
                OnPropertyChanged();
            }
        }
    } = new();

    public int EvictedCount
    {
        get => field;
        private set { if (field != value) { field = value; OnPropertyChanged(); } }
    }

    public List<UnitRecord> AllUnits => State.AllUnits;
    public IReadOnlyList<UnitRecord> BaseScopeUnits => State.BaseScopeUnits;
    public IReadOnlyList<UnitRecord> ScopeUnits => State.ScopeUnits;
    public List<UnitRecord> ShownUnits => State.ShownUnits;
    public string? BaseScopeSig => State.BaseScopeSig;
    public string? ScopeSig => State.ScopeSig;
    public string? FilterSig => State.FilterSig;
    internal long ProjectionInvalidationCount { get; private set; }

    public event EventHandler? BeforeDisplayListReset;
    internal event EventHandler? Cleared;

    public void Clear()
    {
        State.Clear();
        SyncSummaryProperties();
        Cleared?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Clears the Stage-3 display projection signature so the next <see cref="Update"/>
    /// re-evaluates <see cref="ShownUnits"/> without dropping Stage-1/Stage-2 scopes.
    /// </summary>
    public void InvalidateShownProjection()
    {
        ProjectionInvalidationCount++;
        State.InvalidateShownProjection();
    }

    public ReusableFilterCache? CreateReusableFilterCache(UnitFilterSpec targetSpec) =>
        State.CreateReusableFilterCache(targetSpec);

    public ReusableFilterCache? CreateReusableFilterCache(
        UnitFilterSpec targetSpec,
        IReadOnlyDictionary<string, MachineConfig>? settings,
        IReadOnlyList<MachineConfig>? machines = null) =>
        State.CreateReusableFilterCache(targetSpec, settings, machines);

    public bool CanApplyIncremental(
        UnitFilterSpec spec,
        IReadOnlyDictionary<string, MachineConfig>? settings = null,
        int maxUnits = 0) =>
        State.CanApplyIncremental(spec, settings, maxUnits);

    public bool ApplyPrecomputedSnapshot(
        DisplayFilterSnapshot snapshot,
        IReadOnlyDictionary<string, MachineConfig>? settings = null)
    {
        bool applied = State.ApplyPrecomputedSnapshot(snapshot, settings);
        SyncSummaryProperties();
        return applied;
    }

    public bool Update(
        UnitFilterSpec spec,
        IReadOnlyDictionary<string, MachineConfig>? settings = null,
        int maxUnits = 0,
        int trimBatch = -1,
        string? archivePath = "",
        IExportService? exportService = null)
    {
        bool changed = State.Update(spec, settings, maxUnits, trimBatch, archivePath, exportService);
        SyncSummaryProperties();
        return changed;
    }

    public int GetUnitConsecutiveNg(UnitRecord? unit) => State.GetUnitConsecutiveNg(unit);

    private void SyncSummaryProperties()
    {
        DisplayList = State.DisplayList;
        EvictedCount = State.EvictedCount;
    }
}
