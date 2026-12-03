using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using OTPSoftware.Core.Helpers;
using OTPSoftware.Core.Interfaces;
using OTPSoftware.Core.Models;
using OTPSoftware.Core.Services;

namespace OTPSoftware.Core.Display;

/// <summary>
/// Presentation row bound to the result DataGrid. Every property raises <see cref="PropertyChanged"/>
/// so cached rows can be updated in place (e.g. when a fixture's total run count grows).
/// </summary>
public sealed class DisplayRowViewModel : INotifyPropertyChanged, IEquatable<DisplayRowViewModel>
{
    public event PropertyChangedEventHandler? PropertyChanged;

    internal UnitRecord? SourceUnit { get; init; }
    internal int ProjectionGeneration { get; set; }

    public bool Equals(DisplayRowViewModel? other)
    {
        if (other is null)
            return false;

        if (ReferenceEquals(this, other))
            return true;

        return SourceUnit is not null && ReferenceEquals(SourceUnit, other.SourceUnit);
    }

    public override bool Equals(object? obj) => Equals(obj as DisplayRowViewModel);

    public override int GetHashCode() =>
        SourceUnit is not null
            ? RuntimeHelpers.GetHashCode(SourceUnit)
            : RuntimeHelpers.GetHashCode(this);

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public int No
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    }

    public int PassCount
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    }

    public int TotalRuns
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    }

    public string RunDisplay
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = string.Empty;

    public string Source
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = string.Empty;

    public string SourceBg
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = string.Empty;

    public string SourceFg
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = string.Empty;

    public DateTime? Timestamp
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    }

    public string TimeFormatted
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = string.Empty;

    public string PMNT
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = string.Empty;

    public string PanelName
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = string.Empty;

    public string BluName
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = string.Empty;

    public string MesResult
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = string.Empty;

    public bool IsNG
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    }

    public string Errors
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = string.Empty;

    public string StatusText
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = string.Empty;

    public int ConsecutiveNg
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    }

    public string AoiResult
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasAoiOrUnloadData)); } }
    } = string.Empty;

    public string AoiDefectCode
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasAoiOrUnloadData)); } }
    } = string.Empty;

    public string AoiDefectGrade
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = string.Empty;

    public string AoiStatusText
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = string.Empty;

    public bool IsAoiNg
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasAoiOrUnloadData)); } }
    }

    public bool IsAoiOk
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    }

    public string AoiWorkStation
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = string.Empty;

    public double? OtpTotalTimeMs
    {
        get => field;
        set { if (!Nullable.Equals(field, value)) { field = value; OnPropertyChanged(); } }
    }

    public double? AoiTaktTime
    {
        get => field;
        set { if (!Nullable.Equals(field, value)) { field = value; OnPropertyChanged(); } }
    }

    public string TaktTimeText
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = string.Empty;

    public string CameraLogPath
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); } }
    } = string.Empty;

    public IReadOnlyList<AoiDefectPoint> AoiDefects
    {
        get => field;
        set { if (!ReferenceEquals(field, value)) { field = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasAoiOrUnloadData)); } }
    } = [];

    public AoiAbnormalKind AoiAbnormalKind
    {
        get => field;
        set { if (field != value) { field = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasAoiOrUnloadData)); } }
    }

    public bool HasAoiOrUnloadData =>
        IsAoiNg ||
        AoiDefects.Count > 0 ||
        AoiAbnormalKind != AoiAbnormalKind.None ||
        GuiDisplayState.IsMeaningfulAoiValue(AoiDefectCode) ||
        GuiDisplayState.IsMeaningfulAoiValue(AoiResult);
}

/// <summary>
/// Immutable base-scope snapshot reused across off-thread filter passes when source/panel/time and backing units match.
/// </summary>
public sealed record BaseScopeCache(
    IReadOnlyList<UnitRecord> AllUnits,
    IReadOnlyList<UnitRecord> BaseScopeUnits,
    string BaseScopeSig,
    UnitRecord? FirstUnitRef,
    UnitRecord? LastUnitRef);

/// <summary>
/// Zero-copy Stage-1 / Stage-2 snapshot shared via copy-on-write across off-thread filter passes
/// when backing unit boundaries and scope signatures match.
/// </summary>
public sealed record ReusableFilterCache(
    int SourceUnitCount,
    UnitRecord? FirstUnitRef,
    UnitRecord? LastUnitRef,
    string BaseScopeSig,
    IReadOnlyList<UnitRecord>? BaseScopeUnits,
    string? ScopeSig = null,
    IReadOnlyList<UnitRecord>? ScopeUnits = null,
    IReadOnlyDictionary<string, int>? ScopeTotals = null,
    IReadOnlyDictionary<string, int>? ConsecutiveNg = null,
    IReadOnlyDictionary<UnitRecord, int>? ScopedPassCounts = null,
    IReadOnlyDictionary<UnitRecord, int>? UnitConsecutiveNgs = null)
{
    public int AllUnitsCount => SourceUnitCount;
}

/// <summary>
/// Thread-safe precomputed filter projection produced by <see cref="GuiDisplayState.ComputeFilterSnapshot"/>
/// and atomically applied on the UI thread via <see cref="GuiDisplayState.ApplyPrecomputedSnapshot"/>.
/// </summary>
public sealed record DisplayFilterSnapshot(
    UnitFilterSpec Spec,
    string ExpectedSource,
    string BaseScopeSig,
    string ScopeSig,
    string EffectiveFilterSig,
    UnitRecord? FirstUnitRef,
    UnitRecord? LastUnitRef,
    int SourceUnitCount,
    List<UnitRecord> BaseScopeUnits,
    List<UnitRecord> ScopeUnits,
    Dictionary<string, int> ScopeTotals,
    Dictionary<string, int> ConsecutiveNg,
    Dictionary<UnitRecord, int> ScopedPassCounts,
    Dictionary<UnitRecord, int> UnitConsecutiveNgs,
    List<UnitRecord> ShownUnits,
    List<int> ShownPassCounts,
    List<int> ShownConsecutiveNgs,
    bool ReusedStage2 = false,
    bool ReusedStage1 = false);

