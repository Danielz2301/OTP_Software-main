using System.Collections;
using System.Collections.Specialized;
using System.Runtime.CompilerServices;
using OTPSoftware.Core.Display;
using OTPSoftware.Core.Models;
using Xunit;

namespace OTPSoftware.Tests;

public sealed class VirtualizingListAndDisplayStateP2Tests
{
    private static UnitRecord CreateUnit(
        int index,
        string source = "MMAPI120",
        string pmnt = "PMNT-01",
        string panelName = "PANEL_001",
        DateTime? timestamp = null,
        IReadOnlyList<string>? errors = null,
        UnloadRecordInfo? unloadInfo = null) => new()
        {
            Index = index,
            Source = source,
            Pmnt = pmnt,
            PanelName = panelName,
            PassCount = errors is { Count: > 0 } ? 0 : 1,
            TotalRuns = 1,
            Errors = errors ?? [],
            Timestamp = timestamp ?? new DateTime(2026, 12, 1, 8, 0, 0).AddSeconds(index),
            UnloadInfo = unloadInfo
        };

    private static List<UnitRecord> CreateUnits(int count)
    {
        var units = new List<UnitRecord>(count);
        for (int i = 0; i < count; i++)
        {
            units.Add(CreateUnit(
                index: i,
                source: i % 2 == 0 ? "MMAPI120" : "MMAPI110",
                pmnt: $"PMNT-{i % 25:D2}",
                panelName: $"PANEL_{i:D5}",
                errors: i % 7 == 0 ? ["XYLV"] : null,
                unloadInfo: i % 11 == 0
                    ? new UnloadRecordInfo { AoiResult = "NG", AoiDefectCode = "D01" }
                    : i % 5 == 0
                        ? new UnloadRecordInfo { AoiResult = "OK" }
                        : null));
        }

        return units;
    }

    private static void ResetListWithUnits(VirtualizingDisplayRowList list, IReadOnlyList<UnitRecord> units)
    {
        var passCounts = new int[units.Count];
        var consecNgs = new int[units.Count];
        var totals = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < units.Count; i++)
        {
            string key = GuiDisplayState.Key(units[i]);
            totals.TryGetValue(key, out int total);
            totals[key] = ++total;
            passCounts[i] = total;
            consecNgs[i] = units[i].IsNg ? 1 : 0;
        }

        list.Reset(units, passCounts, consecNgs, totals, settings: null);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void MaterializeRangeWithoutRetaining(VirtualizingDisplayRowList list, int startInclusive, int endExclusive)
    {
        for (int i = startInclusive; i < endExclusive; i++)
        {
            _ = list[i];
        }
    }

    [Fact]
    public void VirtualizingDisplayRowList_AfterLruEviction_ResurrectsSameInstanceWhileStronglyHeld()
    {
        var units = CreateUnits(3_000);
        var list = new VirtualizingDisplayRowList();
        ResetListWithUnits(list, units);

        var row0 = list[0];
        MaterializeRangeWithoutRetaining(list, 1, 3_000);

        Assert.Equal(VirtualizingDisplayRowList.DefaultRowCacheCapacity, list.CachedRowCount);
        Assert.True(list.WeakRowCount > 0);
        Assert.True(list.TryGetCachedRow(units[0], out var peeked));
        Assert.True(ReferenceEquals(row0, peeked));
        Assert.Equal(VirtualizingDisplayRowList.DefaultRowCacheCapacity, list.CachedRowCount);

        var resurrected = list[0];
        Assert.True(ReferenceEquals(row0, resurrected));
        Assert.Equal(0, list.IndexOf(row0));
        Assert.True(Equals(list[list.IndexOf(row0)], row0));
        Assert.Equal(VirtualizingDisplayRowList.DefaultRowCacheCapacity, list.CachedRowCount);

        GC.KeepAlive(row0);
    }

    [Fact]
    public void VirtualizingDisplayRowList_EvictedButLiveRow_StillReceivesUnloadAndTotalRunsPropertyChanged()
    {
        var units = CreateUnits(3_000);
        units[0] = CreateUnit(0, source: "MMAPI120", pmnt: "PMNT-LIVE", panelName: "PANEL_LIVE");
        var list = new VirtualizingDisplayRowList();
        ResetListWithUnits(list, units);

        var row0 = list[0];
        MaterializeRangeWithoutRetaining(list, 1, 3_000);

        Assert.Equal(VirtualizingDisplayRowList.DefaultRowCacheCapacity, list.CachedRowCount);
        Assert.True(list.WeakRowCount > 0);

        var changedProps = new List<string>();
        row0.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is not null)
                changedProps.Add(e.PropertyName);
        };

        units[0].ApplyUnloadInfo(new UnloadRecordInfo
        {
            AoiResult = "NG",
            AoiDefectCode = "BRIGHT_DOT"
        });

        bool updated = list.RefreshRowForUnit(units[0]);
        Assert.True(updated);
        Assert.Equal("NG", row0.AoiResult);
        Assert.Equal("BRIGHT_DOT", row0.AoiDefectCode);
        Assert.Contains(nameof(DisplayRowViewModel.AoiResult), changedProps);
        Assert.Contains(nameof(DisplayRowViewModel.AoiDefectCode), changedProps);

        changedProps.Clear();
        list.RefreshTotalRunsForKey(GuiDisplayState.Key(units[0]), 99);
        Assert.Equal(99, row0.TotalRuns);
        Assert.Equal("01/99", row0.RunDisplay);
        Assert.Contains(nameof(DisplayRowViewModel.TotalRuns), changedProps);
        Assert.Contains(nameof(DisplayRowViewModel.RunDisplay), changedProps);

        GC.KeepAlive(row0);
    }

    [Fact]
    public void VirtualizingDisplayRowList_EvictUnitsAndClearItems_RemoveWeakEntriesAndPreventLeak()
    {
        var units = CreateUnits(6_000);
        var list = new VirtualizingDisplayRowList();
        ResetListWithUnits(list, units);

        var held = new List<DisplayRowViewModel>(5_000);
        for (int i = 0; i < 5_000; i++)
        {
            held.Add(list[i]);
        }

        // Scroll past the 5,000 held rows so early rows enter _weakRows without O(N^2) pruning degradation.
        MaterializeRangeWithoutRetaining(list, 5_000, 6_000);

        Assert.Equal(VirtualizingDisplayRowList.DefaultRowCacheCapacity, list.CachedRowCount);
        Assert.True(list.WeakRowCount >= 5_000 - VirtualizingDisplayRowList.DefaultRowCacheCapacity);
        Assert.Equal(42, list.IndexOfUnit(units[42]));
        Assert.Equal(VirtualizingDisplayRowList.DefaultRowCacheCapacity, list.CachedRowCount);

        int weakBeforeEvict = list.WeakRowCount;
        list.EvictUnits([units[0], units[1]]);
        Assert.Equal(weakBeforeEvict - 2, list.WeakRowCount);
        Assert.False(list.TryGetCachedRow(units[0], out _));
        Assert.False(list.TryGetCachedRow(units[1], out _));

        list.ClearItems();
        Assert.Equal(0, list.WeakRowCount);
        Assert.Equal(0, list.CachedRowCount);

        GC.KeepAlive(held);

        // Unreferenced rows must be pruned once dead weak entries exceed the amortized threshold.
        var gcUnits = CreateUnits(7_000);
        var gcList = new VirtualizingDisplayRowList();
        ResetListWithUnits(gcList, gcUnits);
        MaterializeRangeWithoutRetaining(gcList, 0, 5_000);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        MaterializeRangeWithoutRetaining(gcList, 5_000, 7_000);
        Assert.True(
            gcList.WeakRowCount <= VirtualizingDisplayRowList.DefaultRowCacheCapacity,
            $"Expected dead weak rows to be pruned below {VirtualizingDisplayRowList.DefaultRowCacheCapacity}, got {gcList.WeakRowCount}");
    }

    [Fact]
    public void DisplayRowViewModel_EqualsAndGetHashCode_NullSourceUnitFallsBackToReferenceEquality()
    {
        var synth1 = new DisplayRowViewModel { PanelName = "PANEL_001", Source = "MMAPI120", AoiResult = "NG" };
        var synth2 = new DisplayRowViewModel { PanelName = "PANEL_001", Source = "MMAPI120", AoiResult = "NG" };

        Assert.True(synth1.Equals(synth1));
        Assert.False(synth1.Equals(synth2));
        Assert.False(synth2.Equals(synth1));
        Assert.False(synth1.Equals(null));
        Assert.Equal(RuntimeHelpers.GetHashCode(synth1), synth1.GetHashCode());

        var unitA = CreateUnit(0, panelName: "P_A");
        var unitB = CreateUnit(1, panelName: "P_B");
        var rowA1 = new DisplayRowViewModel { SourceUnit = unitA, No = 1, AoiResult = "OK" };
        var rowA2 = new DisplayRowViewModel { SourceUnit = unitA, No = 42, AoiResult = "NG" };
        var rowB = new DisplayRowViewModel { SourceUnit = unitB, No = 1, AoiResult = "OK" };

        Assert.True(rowA1.Equals(rowA2));
        Assert.True(rowA2.Equals(rowA1));
        Assert.Equal(rowA1.GetHashCode(), rowA2.GetHashCode());
        Assert.Equal(RuntimeHelpers.GetHashCode(unitA), rowA1.GetHashCode());
        Assert.False(rowA1.Equals(rowB));
        Assert.False(rowA1.Equals(synth1));
        Assert.False(synth1.Equals(rowA1));

        int initialHash = rowA1.GetHashCode();
        rowA1.No = 777;
        rowA1.AoiResult = "CHANGED";
        Assert.Equal(initialHash, rowA1.GetHashCode());
    }

    [Fact]
    public void ComputeFilterSnapshot_WithMatchingStage2Cache_SkipsStage1AndStage2AndPreservesScopeReference()
    {
        var units = CreateUnits(10_000);
        using var state = new GuiDisplayState();
        state.AllUnits.AddRange(units);

        var initialSpec = new UnitFilterSpec
        {
            SourceName = "MMAPI120",
            PmntPattern = "PMNT-0",
            Status = UnitStatusFilter.All
        };
        state.Rebuild(initialSpec);

        UnitFilterSpec[] stage3Variants =
        [
            initialSpec with { Status = UnitStatusFilter.NgOnly },
            initialSpec with { ApiFilter = ApiResultFilter.ApiNg },
            initialSpec with { DefectType = DefectFilterType.Xylv }
        ];

        foreach (var newSpec in stage3Variants)
        {
            var reusableCache = state.CreateReusableFilterCache(newSpec);
            Assert.NotNull(reusableCache);
            Assert.NotNull(reusableCache.ScopeUnits);
            Assert.True(ReferenceEquals(state.ScopeUnits, reusableCache.ScopeUnits));

            var cachedSnapshot = GuiDisplayState.ComputeFilterSnapshot(units, newSpec, null, null, reusableCache);
            var coldSnapshot = GuiDisplayState.ComputeFilterSnapshot(units, newSpec, null, null, (ReusableFilterCache?)null);

            Assert.True(cachedSnapshot.ReusedStage2);
            Assert.False(coldSnapshot.ReusedStage2);
            Assert.True(ReferenceEquals(cachedSnapshot.ScopeUnits, reusableCache.ScopeUnits));
            Assert.True(ReferenceEquals(cachedSnapshot.ScopeTotals, reusableCache.ScopeTotals));
            Assert.True(ReferenceEquals(cachedSnapshot.ConsecutiveNg, reusableCache.ConsecutiveNg));

            Assert.Equal(coldSnapshot.BaseScopeSig, cachedSnapshot.BaseScopeSig);
            Assert.Equal(coldSnapshot.ScopeSig, cachedSnapshot.ScopeSig);
            Assert.Equal(coldSnapshot.EffectiveFilterSig, cachedSnapshot.EffectiveFilterSig);
            Assert.Equal(coldSnapshot.SourceUnitCount, cachedSnapshot.SourceUnitCount);
            Assert.Equal(coldSnapshot.ScopeUnits, cachedSnapshot.ScopeUnits);
            Assert.Equal(coldSnapshot.ShownUnits, cachedSnapshot.ShownUnits);
            Assert.Equal(coldSnapshot.ShownPassCounts, cachedSnapshot.ShownPassCounts);
            Assert.Equal(coldSnapshot.ShownConsecutiveNgs, cachedSnapshot.ShownConsecutiveNgs);
            Assert.Equal(coldSnapshot.ScopeTotals.Count, cachedSnapshot.ScopeTotals.Count);
            foreach (var kv in coldSnapshot.ScopeTotals)
            {
                Assert.Equal(kv.Value, cachedSnapshot.ScopeTotals[kv.Key]);
            }
            Assert.Equal(coldSnapshot.ConsecutiveNg.Count, cachedSnapshot.ConsecutiveNg.Count);
            foreach (var kv in coldSnapshot.ConsecutiveNg)
            {
                Assert.Equal(kv.Value, cachedSnapshot.ConsecutiveNg[kv.Key]);
            }
        }

        // Changing Stage-2 PMNT still hits Stage-1 without hitting Stage-2.
        var pmntChangeSpec = initialSpec with { PmntPattern = "PMNT-1" };
        var stage1Cache = state.CreateReusableFilterCache(pmntChangeSpec);
        Assert.NotNull(stage1Cache);
        Assert.NotNull(stage1Cache.BaseScopeUnits);
        Assert.Null(stage1Cache.ScopeUnits);

        var stage1Snapshot = GuiDisplayState.ComputeFilterSnapshot(units, pmntChangeSpec, null, null, stage1Cache);
        var stage1Cold = GuiDisplayState.ComputeFilterSnapshot(units, pmntChangeSpec, null, null, (ReusableFilterCache?)null);
        Assert.False(stage1Snapshot.ReusedStage2);
        Assert.Equal(stage1Cold.ShownUnits, stage1Snapshot.ShownUnits);

        // Changing Stage-1 Source returns null cache.
        var stage1MissSpec = initialSpec with { SourceName = "MMAPI110" };
        Assert.Null(state.CreateReusableFilterCache(stage1MissSpec));
    }

    [Fact]
    public void ComputeFilterSnapshot_FixtureKeyMatchesOrdinalIgnoreCaseSemantics()
    {
        var units = new List<UnitRecord>
        {
            CreateUnit(0, source: "M1", pmnt: "p1", errors: null),
            CreateUnit(1, source: "m1", pmnt: "P1", errors: ["XYLV"]),
            CreateUnit(2, source: "M1", pmnt: "P1", errors: ["POWER"]),
            CreateUnit(3, source: "m1", pmnt: "p1", errors: null),
            CreateUnit(4, source: "M1", pmnt: "p1", errors: ["FLICKER"]),
            CreateUnit(5, source: "M1", pmnt: string.Empty, errors: ["XYLV"])
        };

        var snapshot = GuiDisplayState.ComputeFilterSnapshot(
            units,
            new UnitFilterSpec(),
            settings: null,
            machines: null,
            reusableCache: (ReusableFilterCache?)null);

        Assert.Single(snapshot.ScopeTotals);
        Assert.Equal(5, snapshot.ScopeTotals["M1_p1"]);
        Assert.Equal(5, snapshot.ScopeTotals["m1_P1"]);

        Assert.Single(snapshot.ConsecutiveNg);
        Assert.Equal(1, snapshot.ConsecutiveNg["m1_P1"]);

        Assert.Equal(1, snapshot.ScopedPassCounts[units[0]]);
        Assert.Equal(2, snapshot.ScopedPassCounts[units[1]]);
        Assert.Equal(3, snapshot.ScopedPassCounts[units[2]]);
        Assert.Equal(4, snapshot.ScopedPassCounts[units[3]]);
        Assert.Equal(5, snapshot.ScopedPassCounts[units[4]]);
        Assert.False(snapshot.ScopedPassCounts.ContainsKey(units[5]));

        Assert.Equal([1, 2, 3, 4, 5, 0], snapshot.ShownPassCounts);
        Assert.Equal([0, 1, 2, 0, 1, 0], snapshot.ShownConsecutiveNgs);
    }

    [Fact]
    public void ComputeFilterSnapshot_WithStage1AndStage2Cache_SkipsElementReadsAndSupportsEmptyPlaceholder()
    {
        var units = CreateUnits(500);
        using var state = new GuiDisplayState();
        state.AllUnits.AddRange(units);

        var spec = new UnitFilterSpec { SourceName = "MMAPI120", PmntPattern = "PMNT-0" };
        state.Rebuild(spec);

        var stage2Spec = spec with { Status = UnitStatusFilter.NgOnly };
        var stage2Cache = state.CreateReusableFilterCache(stage2Spec);
        Assert.NotNull(stage2Cache);

        var guarded = new MiddleAccessThrowingList(units);
        var fromGuarded = GuiDisplayState.ComputeFilterSnapshot(guarded, stage2Spec, null, null, stage2Cache);
        var fromEmptyPlaceholder = GuiDisplayState.ComputeFilterSnapshot([], stage2Spec, null, null, stage2Cache);
        var cold = GuiDisplayState.ComputeFilterSnapshot(units, stage2Spec, null, null, (ReusableFilterCache?)null);

        Assert.True(fromGuarded.ReusedStage2);
        Assert.True(fromEmptyPlaceholder.ReusedStage2);
        Assert.Equal(cold.SourceUnitCount, fromEmptyPlaceholder.SourceUnitCount);
        Assert.Equal(cold.ShownUnits, fromEmptyPlaceholder.ShownUnits);
        Assert.Equal(cold.ShownUnits, fromGuarded.ShownUnits);

        var stage1Spec = spec with { PmntPattern = "PMNT-1" };
        var stage1Cache = state.CreateReusableFilterCache(stage1Spec);
        Assert.NotNull(stage1Cache);
        var stage1FromEmpty = GuiDisplayState.ComputeFilterSnapshot([], stage1Spec, null, null, stage1Cache);
        var stage1Cold = GuiDisplayState.ComputeFilterSnapshot(units, stage1Spec, null, null, (ReusableFilterCache?)null);
        Assert.Equal(stage1Cold.SourceUnitCount, stage1FromEmpty.SourceUnitCount);
        Assert.Equal(stage1Cold.ShownUnits, stage1FromEmpty.ShownUnits);
    }

    [Fact]
    public void GuiDisplayState_CowProtectsCacheDuringMutationsAndStage2ApplyHandlesBaseScopeSafely()
    {
        var units = CreateUnits(100);
        using var state = new GuiDisplayState();
        state.AllUnits.AddRange(units);

        var spec = new UnitFilterSpec { SourceName = "MMAPI120" };
        state.Rebuild(spec);

        var ngSpec = spec with { Status = UnitStatusFilter.NgOnly };
        var cache = state.CreateReusableFilterCache(ngSpec);
        Assert.NotNull(cache);
        Assert.NotNull(cache.ScopeTotals);
        int cachedBaseCount = cache.BaseScopeUnits!.Count;
        int cachedScopeCount = cache.ScopeUnits!.Count;
        int cachedTotalM1P0 = cache.ScopeTotals["MMAPI120_PMNT-00"];

        // Mutate state incrementally: CoW must leave shared cache untouched.
        state.AllUnits.Add(CreateUnit(100, source: "MMAPI120", pmnt: "PMNT-00", errors: ["XYLV"]));
        state.AddIncremental(spec);

        Assert.Equal(cachedBaseCount, cache.BaseScopeUnits.Count);
        Assert.Equal(cachedScopeCount, cache.ScopeUnits.Count);
        Assert.Equal(cachedTotalM1P0, cache.ScopeTotals["MMAPI120_PMNT-00"]);
        Assert.Equal(cachedBaseCount + 1, state.BaseScopeUnits.Count);
        Assert.Equal(cachedScopeCount + 1, state.ScopeUnits.Count);

        // Apply stale Stage-2 snapshot (100 units) onto state that already advanced to 101 units:
        // BaseScopeSig must be invalidated so subsequent Update rebuilds cleanly without duplicate units.
        var staleSnapshot = GuiDisplayState.ComputeFilterSnapshot([], ngSpec, null, null, cache);
        Assert.True(staleSnapshot.ReusedStage2);
        Assert.True(state.ApplyPrecomputedSnapshot(staleSnapshot));
        Assert.Null(state.BaseScopeSig);
        Assert.False(state.CanApplyIncremental(ngSpec));

        state.Update(ngSpec);
        Assert.Equal(cachedBaseCount + 1, state.BaseScopeUnits.Count);
        Assert.Equal(cachedScopeCount + 1, state.ScopeUnits.Count);
        Assert.Equal(cachedBaseCount, cache.BaseScopeUnits!.Count);
        Assert.Equal(cachedScopeCount, cache.ScopeUnits!.Count);
        Assert.Equal(cachedTotalM1P0, cache.ScopeTotals!["MMAPI120_PMNT-00"]);

        // Now verify matching Stage-2 snapshot retains BaseScopeUnits and keeps incremental updates enabled.
        var matchingCache = state.CreateReusableFilterCache(spec);
        Assert.NotNull(matchingCache);
        var matchingSnapshot = GuiDisplayState.ComputeFilterSnapshot([], spec, null, null, matchingCache);
        Assert.True(matchingSnapshot.ReusedStage2);
        Assert.True(state.ApplyPrecomputedSnapshot(matchingSnapshot));
        Assert.NotNull(state.BaseScopeSig);
        Assert.Equal(cachedBaseCount + 1, state.BaseScopeUnits.Count);
        Assert.True(state.CanApplyIncremental(spec));

        state.AllUnits.Add(CreateUnit(101, source: "MMAPI120", pmnt: "PMNT-00"));
        state.Update(spec);
        Assert.Equal(cachedBaseCount + 2, state.BaseScopeUnits.Count);
        Assert.Equal(cachedBaseCount + 1, matchingCache.BaseScopeUnits!.Count);
        Assert.Equal(cachedScopeCount + 1, matchingCache.ScopeUnits!.Count);
    }

    [Fact]
    public void GuiDisplayState_ApplyPrecomputedSnapshot_WithStaleStage1Cache_PreservesCowOnSubsequentUpdate()
    {
        var units = CreateUnits(100);
        using var state = new GuiDisplayState();
        state.AllUnits.AddRange(units);

        var initialSpec = new UnitFilterSpec { SourceName = "MMAPI120" };
        state.Rebuild(initialSpec);

        var pmntSpec = initialSpec with { PmntPattern = "PMNT-00" };
        var stage1Cache = state.CreateReusableFilterCache(pmntSpec);
        Assert.NotNull(stage1Cache);
        Assert.Null(stage1Cache.ScopeUnits);
        int cachedBaseCount = stage1Cache.BaseScopeUnits!.Count;

        // Intervening incremental update detaches state's _baseScopeUnits via CoW.
        state.AllUnits.Add(CreateUnit(100, source: "MMAPI120", pmnt: "PMNT-00", errors: ["XYLV"]));
        state.AddIncremental(initialSpec);
        Assert.Equal(cachedBaseCount, stage1Cache.BaseScopeUnits.Count);
        Assert.Equal(cachedBaseCount + 1, state.BaseScopeUnits.Count);

        // Compute and apply stale Stage-1 snapshot (100 units) back onto 101-unit state.
        var staleStage1Snapshot = GuiDisplayState.ComputeFilterSnapshot([], pmntSpec, null, null, stage1Cache);
        Assert.True(staleStage1Snapshot.ReusedStage1);
        Assert.False(staleStage1Snapshot.ReusedStage2);
        Assert.True(state.ApplyPrecomputedSnapshot(staleStage1Snapshot));
        Assert.True(state.CanApplyIncremental(pmntSpec));

        // Catch-up Update executes AddIncrementalCore on the re-attached BaseScopeUnits; CoW must protect stage1Cache!
        state.Update(pmntSpec);
        Assert.Equal(cachedBaseCount + 1, state.BaseScopeUnits.Count);
        Assert.Equal(cachedBaseCount, stage1Cache.BaseScopeUnits.Count);

        // And a subsequent full Rebuild also leaves stage1Cache untouched.
        state.Update(pmntSpec with { SourceName = "MMAPI110" });
        Assert.Equal(cachedBaseCount, stage1Cache.BaseScopeUnits.Count);
    }

    [Fact]
    public void BeforeDisplayListReset_FiresBeforeResetAndLargeAppendBatch_NotSmallAppendBatch()
    {
        using var state = new GuiDisplayState();
        var spec = new UnitFilterSpec();

        int beforeResetCount = 0;
        int resetCollectionCount = 0;
        int addCollectionCount = 0;
        var eventOrder = new List<string>();

        state.BeforeDisplayListReset += (_, _) =>
        {
            beforeResetCount++;
            eventOrder.Add("BeforeReset");
        };
        state.DisplayList.CollectionChanged += (_, e) =>
        {
            if (e.Action == NotifyCollectionChangedAction.Reset)
            {
                resetCollectionCount++;
                eventOrder.Add("CollectionReset");
            }
            else if (e.Action == NotifyCollectionChangedAction.Add)
            {
                addCollectionCount++;
            }
        };

        state.AllUnits.AddRange(CreateUnits(10));
        state.Rebuild(spec);
        Assert.Equal(1, beforeResetCount);
        Assert.Equal(1, resetCollectionCount);
        Assert.Equal(["BeforeReset", "CollectionReset"], eventOrder);

        // Small AppendBatch (<= 32) emits single-item Add notifications without Reset.
        for (int i = 10; i < 15; i++)
        {
            state.AllUnits.Add(CreateUnit(i));
        }
        Assert.True(state.CanApplyIncremental(spec));
        state.AddIncremental(spec);
        Assert.Equal(1, beforeResetCount);
        Assert.Equal(1, resetCollectionCount);
        Assert.Equal(5, addCollectionCount);

        // Large AppendBatch (> 32) triggers BeforeDisplayListReset before CollectionChanged(Reset).
        eventOrder.Clear();
        for (int i = 15; i < 48; i++)
        {
            state.AllUnits.Add(CreateUnit(i));
        }
        Assert.True(state.CanApplyIncremental(spec));
        state.AddIncremental(spec);
        Assert.Equal(2, beforeResetCount);
        Assert.Equal(2, resetCollectionCount);
        Assert.Equal(["BeforeReset", "CollectionReset"], eventOrder);

        // Clear also triggers BeforeDisplayListReset before CollectionChanged(Reset).
        eventOrder.Clear();
        state.Clear();
        Assert.Equal(3, beforeResetCount);
        Assert.Equal(3, resetCollectionCount);
        Assert.Equal(["BeforeReset", "CollectionReset"], eventOrder);
    }

    [Fact]
    public void VirtualizingDisplayRowList_ResetOverflowAndSmallProjectionEviction_DemoteAndResurrectLiveRows()
    {
        var units = CreateUnits(2_500);
        var list = new VirtualizingDisplayRowList();
        ResetListWithUnits(list, units.GetRange(0, 100));

        var row5 = list[5];
        var row10 = list[10];

        // Small projection Reset excluding units[5], then Restoring units[5]: must resurrect via _weakRows.
        ResetListWithUnits(list, units.GetRange(10, 20));
        Assert.True(list.TryGetCachedRow(units[5], out var demotedRow5));
        Assert.True(ReferenceEquals(row5, demotedRow5));
        Assert.Equal(0, list.IndexOf(row10)); // Updated No=1, ProjectionGeneration matches.

        // Reset overflow (> 2,048) must demote cached rows into _weakRows rather than dropping them.
        ResetListWithUnits(list, units);
        Assert.Equal(0, list.CachedRowCount);
        Assert.True(list.WeakRowCount >= 2);
        Assert.Equal(5, list.IndexOf(row5)); // Fallback IndexOfUnit finds index even before materialization.
        Assert.True(ReferenceEquals(row5, list[5]));
        Assert.True(ReferenceEquals(row10, list[10]));

        GC.KeepAlive(row5);
        GC.KeepAlive(row10);
    }

    [Fact]
    public void GuiDisplayState_CowProtectsCache_AcrossTrimPruneRebuildAndClear()
    {
        var baseTime = new DateTime(2026, 12, 1, 8, 0, 0);
        var units = new List<UnitRecord>(50);
        for (int i = 0; i < 50; i++)
        {
            units.Add(CreateUnit(i, source: "MMAPI120", pmnt: $"PMNT-{i % 5}", timestamp: baseTime.AddMinutes(i)));
        }

        var spec = new UnitFilterSpec { SourceName = "MMAPI120" };

        // 1. InvokeSlidingWindowTrim
        using (var state = new GuiDisplayState())
        {
            state.AllUnits.AddRange(units);
            state.Rebuild(spec);
            var cache = state.CreateReusableFilterCache(spec);
            Assert.NotNull(cache);

            int trimmed = state.InvokeSlidingWindowTrim(maxUnits: 40, trimBatch: 0);
            Assert.Equal(10, trimmed);
            Assert.Equal(50, cache.ScopeUnits!.Count);
            Assert.Equal(50, cache.ScopedPassCounts!.Count);
            Assert.Equal(50, cache.UnitConsecutiveNgs!.Count);
        }

        // 2. PruneExpiredUnits
        using (var state = new GuiDisplayState())
        {
            state.AllUnits.AddRange(units);
            state.Rebuild(spec);
            var cache = state.CreateReusableFilterCache(spec);
            Assert.NotNull(cache);

            int pruned = state.PruneExpiredUnits(baseTime.AddMinutes(10).Ticks);
            Assert.Equal(10, pruned);
            Assert.Equal(50, cache.ScopeUnits!.Count);
            Assert.Equal(50, cache.ScopedPassCounts!.Count);
        }

        // 3. Rebuild + Clear
        using (var state = new GuiDisplayState())
        {
            state.AllUnits.AddRange(units);
            state.Rebuild(spec);
            var cache = state.CreateReusableFilterCache(spec);
            Assert.NotNull(cache);

            state.Rebuild(new UnitFilterSpec { SourceName = "MMAPI110" });
            Assert.Equal(50, cache.BaseScopeUnits!.Count);
            Assert.Equal(50, cache.ScopeUnits!.Count);

            var cache2 = state.CreateReusableFilterCache(new UnitFilterSpec { SourceName = "MMAPI110" });
            Assert.NotNull(cache2);
            state.Clear();
            Assert.Empty(cache2.ScopeUnits!);
            Assert.Equal(50, cache.ScopeUnits.Count);
        }
    }

    [Fact]
    public void ComputeFilterSnapshot_EmptySnapshotWithPartialCache_DoesNotEmitBogusEmptySnapshot()
    {
        var units = CreateUnits(500);
        using var state = new GuiDisplayState();
        state.AllUnits.AddRange(units);

        var spec = new UnitFilterSpec { SourceName = "MMAPI120", PmntPattern = "PMNT-0" };
        state.Rebuild(spec);
        int expectedShownCount = state.ShownUnits.Count;
        Assert.True(expectedShownCount > 0);

        var fullCache = state.CreateReusableFilterCache(spec);
        Assert.NotNull(fullCache);

        // Partial cache: BaseScopeUnits is null AND Stage-2 misses due to PMNT change.
        var partialCachePmntMiss = fullCache with { BaseScopeUnits = null };
        var pmntMissSpec = spec with { PmntPattern = "PMNT-1" };
        var expectedColdPmntMiss = GuiDisplayState.ComputeFilterSnapshot(units, pmntMissSpec, null, null, (ReusableFilterCache?)null);
        var snapshot1 = GuiDisplayState.ComputeFilterSnapshot([], pmntMissSpec, null, null, partialCachePmntMiss);

        Assert.Equal(0, snapshot1.SourceUnitCount);
        Assert.Null(snapshot1.FirstUnitRef);
        Assert.Null(snapshot1.LastUnitRef);
        Assert.Empty(snapshot1.ShownUnits);
        Assert.False(snapshot1.ReusedStage1);
        Assert.False(snapshot1.ReusedStage2);
        Assert.True(state.ApplyPrecomputedSnapshot(snapshot1));
        state.Update(pmntMissSpec);
        Assert.Equal(expectedColdPmntMiss.ShownUnits, state.ShownUnits);

        // Partial cache: BaseScopeUnits is null AND Stage-2 ScopeUnits is null even on same ScopeSig.
        state.Rebuild(spec);
        var partialCacheIncompleteStage2 = fullCache with { BaseScopeUnits = null, ScopeUnits = null };
        var snapshot2 = GuiDisplayState.ComputeFilterSnapshot([], spec, null, null, partialCacheIncompleteStage2);

        Assert.Equal(0, snapshot2.SourceUnitCount);
        Assert.Null(snapshot2.FirstUnitRef);
        Assert.Null(snapshot2.LastUnitRef);
        Assert.Empty(snapshot2.ShownUnits);
        Assert.False(snapshot2.ReusedStage1);
        Assert.False(snapshot2.ReusedStage2);
        Assert.True(state.ApplyPrecomputedSnapshot(snapshot2));
        state.Update(spec);
        Assert.Equal(expectedShownCount, state.ShownUnits.Count);
    }

    private sealed class MiddleAccessThrowingList(IReadOnlyList<UnitRecord> inner) : IReadOnlyList<UnitRecord>
    {
        public int Count => inner.Count;

        public UnitRecord this[int index]
        {
            get
            {
                if (index > 0 && index < inner.Count - 1)
                    throw new InvalidOperationException($"Unexpected element read at index {index}");
                return inner[index];
            }
        }

        public IEnumerator<UnitRecord> GetEnumerator() => throw new InvalidOperationException("Unexpected enumeration");
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
