using OTPSoftware.App.Interfaces;
using OTPSoftware.App.Services;
using OTPSoftware.App.ViewModels;
using OTPSoftware.Core.Display;
using OTPSoftware.Core.Models;
using OTPSoftware.Core.Services;
using Xunit;

namespace OTPSoftware.Tests;

public sealed class MesDetailMultiRunP1Tests
{
    private static AoiDefectPoint CreatePoint(
        float normX,
        float normY,
        string defectCode = "MDBRP",
        string defectGrade = "C",
        float sizeRealMm = 0.8f,
        float areaRealMm2 = 0.64f) =>
        new()
        {
            NormX = normX,
            NormY = normY,
            PanelX = (ushort)Math.Round(normX * NormalizedRect.PanelReferenceWidth),
            PanelY = (ushort)Math.Round(normY * NormalizedRect.PanelReferenceHeight),
            DefectCode = defectCode,
            DefectGrade = defectGrade,
            CameraName = "Cam1",
            PicName = "B0",
            SizeRealMm = sizeRealMm,
            AreaRealMm2 = areaRealMm2
        };

    private static DisplayRowViewModel CreateDisplayRow(
        string panelName,
        IReadOnlyList<string> otpErrors,
        string aoiResult,
        string aoiDefectCode,
        string aoiDefectGrade,
        IReadOnlyList<AoiDefectPoint> aoiDefects,
        string workStation = "AOI1",
        double? aoiTaktTime = 3.4,
        double? otpTotalTimeMs = 820,
        AoiAbnormalKind aoiAbnormalKind = AoiAbnormalKind.None)
    {
        var timestamp = new DateTime(2026, 11, 30, 10, 0, 0);
        var unload = new UnloadRecordInfo
        {
            Machine = "MMAPI110",
            PanelName = panelName,
            Timestamp = timestamp.AddSeconds(10),
            AoiResult = aoiResult,
            AoiDefectCode = aoiDefectCode,
            AoiDefectGrade = aoiDefectGrade,
            AoiWorkStation = workStation,
            AoiTaktTime = aoiTaktTime,
            OtpTotalTimeMs = otpTotalTimeMs,
            AoiDefects = aoiDefects,
            AoiAbnormalKind = aoiAbnormalKind
        };

        var unit = new UnitRecord
        {
            Index = 1,
            Source = "MMAPI110",
            Pmnt = "PMNT-1A",
            PassCount = 1,
            TotalRuns = 2,
            PanelName = panelName,
            BluName = "BLU-1",
            Errors = otpErrors,
            Timestamp = timestamp,
            MesResult = "Successful",
            UnloadInfo = unload
        };

        return GuiDisplayState.NewDisplayItem(1, unit);
    }

    private static MesDetailViewModel CreateViewModel(
        DisplayRowViewModel item,
        IReadOnlyList<MesPanelDetailRecord> details,
        Func<DisplayRowViewModel, CancellationToken, Task<MesDetailLoadPayload?>>? mesFallbackLoaderAsync = null) =>
        new(
            item,
            details,
            mesLogPath: @"C:\Logs\MES_1.log",
            localizationService: new LocalizationService("en"),
            defectDictionary: new AoiDefectDictionaryService(),
            mesFallbackLoaderAsync: mesFallbackLoaderAsync);

    [Fact]
    public async Task MultiRun_SwitchToAoiOkRun_DoesNotLeakNgItemAoiBadgeOrDefects()
    {
        await WpfStaTestHelper.RunAsync(() =>
        {
            var point1 = CreatePoint(0.25f, 0.35f, defectCode: "MDBRP", defectGrade: "C", sizeRealMm: 1.2f);
            DisplayRowViewModel item = CreateDisplayRow(
                panelName: "PANEL_MULTI_OK",
                otpErrors: ["XYLV"],
                aoiResult: "NG",
                aoiDefectCode: "MDBRP",
                aoiDefectGrade: "C",
                aoiDefects: [point1]);

            var run0Ng = new MesPanelDetailRecord
            {
                Machine = "MMAPI110",
                PanelName = "PANEL_MULTI_OK",
                LogTime = "2026-11-30 10:00:00",
                TestResult = "NG",
                MesResult = "Successful",
                OtpDefectCode = "[OTP-XYLV-NG]",
                Parameters = [new MesParameterRow(1, "XYLV", "White_Lv", "250", ">= 300.000", "NG", MesEvaluationStatus.Ng)],
                WorkStation = "AOI1",
                AoiResult = "NG",
                AoiDefectCode = "MDBRP",
                AoiDefectGrade = "C",
                AoiTaktTime = 2.5,
                OtpTotalTimeMs = 900,
                AoiDefects = [point1],
                HasUnloadAoiData = true
            };

            var run1Ok = new MesPanelDetailRecord
            {
                Machine = "MMAPI110",
                PanelName = "PANEL_MULTI_OK",
                LogTime = "2026-11-30 10:05:00",
                TestResult = "OK",
                MesResult = "Successful",
                OtpDefectCode = "[OTP-XYLV-OK]",
                Parameters = [new MesParameterRow(1, "XYLV", "White_Lv", "350", ">= 300.000", "OK", MesEvaluationStatus.Ok)],
                WorkStation = "AOI2",
                AoiResult = "OK",
                AoiDefectCode = string.Empty,
                AoiDefectGrade = string.Empty,
                AoiTaktTime = 1.8,
                OtpTotalTimeMs = 700,
                AoiDefects = [],
                HasUnloadAoiData = true
            };

            using var vm = CreateViewModel(item, [run0Ng, run1Ok]);

            Assert.True(vm.IsMultiRun);
            Assert.Equal(1, vm.SelectedRunIndex);
            Assert.Equal("OK", vm.AoiStatusText);
            Assert.DoesNotContain("MDBRP", vm.AoiStatusText, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("#10B981", vm.AoiStatusForeground);
            Assert.Equal("OK", vm.OtpStatusText);
            Assert.Equal("#10B981", vm.OtpStatusForeground);
            Assert.Equal("-", vm.DefectCodes);
            Assert.Empty(vm.DefectRows);
            Assert.Equal("AOI OK — No optical defects reported", vm.SpatialEmptyStateMessage);

            vm.SelectedRunIndex = 0;

            Assert.StartsWith("NG", vm.AoiStatusText, StringComparison.Ordinal);
            Assert.Contains("亮点", vm.AoiStatusText, StringComparison.Ordinal);
            Assert.Equal("#EF4444", vm.AoiStatusForeground);
            Assert.StartsWith("NG", vm.OtpStatusText, StringComparison.Ordinal);
            Assert.Equal("#EF4444", vm.OtpStatusForeground);
            AoiDefectRowViewModel run0Row = Assert.Single(vm.DefectRows);
            Assert.Contains("MDBRP", run0Row.DefectCodeDisplay, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("Bright Dot", run0Row.GroupDisplay);
            vm.SelectedDefectRow = run0Row;

            vm.SelectedRunIndex = 1;

            Assert.Equal("OK", vm.AoiStatusText);
            Assert.Equal("#10B981", vm.AoiStatusForeground);
            Assert.Equal("OK", vm.OtpStatusText);
            Assert.Equal("#10B981", vm.OtpStatusForeground);
            Assert.Equal("-", vm.DefectCodes);
            Assert.Empty(vm.DefectRows);
            Assert.Null(vm.SelectedDefectRow);
        });
    }

    [Fact]
    public async Task MultiRun_SwitchBetweenTwoAoiNgRuns_RefreshesSpatialMapDefectRows()
    {
        await WpfStaTestHelper.RunAsync(() =>
        {
            var run0Point = CreatePoint(0.2f, 0.2f, defectCode: "MDBRP", sizeRealMm: 1.5f);
            var run1PointA = CreatePoint(0.8f, 0.8f, defectCode: "MDBRP", sizeRealMm: 2.1f);
            var run1PointB = CreatePoint(0.9f, 0.1f, defectCode: "MDBRP", sizeRealMm: 0.9f);

            DisplayRowViewModel item = CreateDisplayRow(
                panelName: "PANEL_TWO_NG",
                otpErrors: [],
                aoiResult: "NG",
                aoiDefectCode: "MDBRP",
                aoiDefectGrade: "C",
                aoiDefects: [run1PointA, run1PointB]);

            var run0 = new MesPanelDetailRecord
            {
                Machine = "MMAPI110",
                PanelName = "PANEL_TWO_NG",
                LogTime = "2026-11-30 10:00:00",
                TestResult = "OK",
                OtpDefectCode = "[OTP-XYLV-OK]",
                Parameters = [new MesParameterRow(1, "XYLV", "White_Lv", "340", ">= 300.000", "OK", MesEvaluationStatus.Ok)],
                AoiResult = "NG",
                AoiDefectCode = "MDBRP",
                AoiDefectGrade = "C",
                AoiDefects = [run0Point],
                HasUnloadAoiData = true
            };

            var run1 = new MesPanelDetailRecord
            {
                Machine = "MMAPI110",
                PanelName = "PANEL_TWO_NG",
                LogTime = "2026-11-30 10:05:00",
                TestResult = "OK",
                OtpDefectCode = "[OTP-XYLV-OK]",
                Parameters = [new MesParameterRow(1, "XYLV", "White_Lv", "345", ">= 300.000", "OK", MesEvaluationStatus.Ok)],
                AoiResult = "NG",
                AoiDefectCode = "MDBRP",
                AoiDefectGrade = "C",
                AoiDefects = [run1PointA, run1PointB],
                HasUnloadAoiData = true
            };

            using var vm = CreateViewModel(item, [run0, run1]);

            Assert.Equal(1, vm.SelectedRunIndex);
            Assert.Equal(2, vm.DefectRows.Count);
            Assert.Equal(0.8f, vm.DefectRows[0].Point.NormX);
            Assert.Equal(0.8f, vm.DefectRows[0].Point.NormY);
            Assert.Equal(0.9f, vm.DefectRows[1].Point.NormX);
            Assert.Equal(0.1f, vm.DefectRows[1].Point.NormY);
            AoiDefectRowViewModel initialSelected = vm.DefectRows[0];
            vm.SelectedDefectRow = initialSelected;

            vm.SelectedRunIndex = 0;

            AoiDefectRowViewModel run0Row = Assert.Single(vm.DefectRows);
            Assert.Equal(0.2f, run0Row.Point.NormX);
            Assert.Equal(0.2f, run0Row.Point.NormY);
            Assert.Equal(1.5f, run0Row.Point.SizeRealMm);
            Assert.Null(vm.SelectedDefectRow);
            vm.SelectedDefectRow = run0Row;

            vm.SelectedRunIndex = 1;

            Assert.Equal(2, vm.DefectRows.Count);
            Assert.Equal(0.8f, vm.DefectRows[0].Point.NormX);
            Assert.Equal(0.9f, vm.DefectRows[1].Point.NormX);
            Assert.Null(vm.SelectedDefectRow);
            Assert.NotSame(run0Row, vm.DefectRows[0]);
        });
    }

    [Fact]
    public async Task SingleRun_Tier3MesLogWithoutUnloadMetadata_PreservesItemAoiMapFallback()
    {
        await WpfStaTestHelper.RunAsync(() =>
        {
            var point1 = CreatePoint(0.4f, 0.6f, defectCode: "MDBRP", defectGrade: "C", sizeRealMm: 1.1f);
            DisplayRowViewModel item = CreateDisplayRow(
                panelName: "PANEL_TIER3_FALLBACK",
                otpErrors: ["XYLV"],
                aoiResult: "NG",
                aoiDefectCode: "MDBRP",
                aoiDefectGrade: "C",
                aoiDefects: [point1],
                workStation: "AOI-T3",
                aoiTaktTime: 2.2,
                otpTotalTimeMs: 650);

            var tier3Entry = new MesPanelDetailRecord
            {
                Machine = "MMAPI110",
                PanelName = "PANEL_TIER3_FALLBACK",
                LogTime = "2026-11-30 10:02:00",
                TestResult = "OK",
                MesResult = "Successful",
                OtpDefectCode = "[OTP-XYLV-OK]",
                Parameters = [new MesParameterRow(1, "XYLV", "White_Lv", "355", ">= 300.000", "OK", MesEvaluationStatus.Ok)],
                AoiResult = string.Empty,
                AoiDefectCode = string.Empty,
                AoiDefectGrade = string.Empty,
                AoiDefects = [],
                HasUnloadAoiData = false
            };

            using var vm = CreateViewModel(item, [tier3Entry]);

            Assert.False(vm.IsMultiRun);
            Assert.Equal("OK", vm.OtpStatusText);
            Assert.Equal("#10B981", vm.OtpStatusForeground);
            Assert.StartsWith("NG", vm.AoiStatusText, StringComparison.Ordinal);
            Assert.Equal("#EF4444", vm.AoiStatusForeground);
            Assert.Equal("AOI-T3", vm.AoiWorkStation);
            Assert.Equal("2.2s (OTP 650 ms)", vm.TaktTimeDisplay);
            AoiDefectRowViewModel row = Assert.Single(vm.DefectRows);
            Assert.Equal(0.4f, row.Point.NormX);
            Assert.Equal(0.6f, row.Point.NormY);
            Assert.Equal("亮点", vm.DefectCodes);
        });
    }

    [Fact]
    public async Task MultiRun_SwitchRuns_IsolatesWorkStationTaktTimeAbnormalKindAndEmptyState()
    {
        await WpfStaTestHelper.RunAsync(() =>
        {
            DisplayRowViewModel item = CreateDisplayRow(
                panelName: "PANEL_ISOLATED_META",
                otpErrors: ["XYLV"],
                aoiResult: "OK",
                aoiDefectCode: string.Empty,
                aoiDefectGrade: string.Empty,
                aoiDefects: [],
                workStation: "WS_STALE_ITEM",
                aoiTaktTime: 9.9,
                otpTotalTimeMs: 999);

            var run0Abnormal = new MesPanelDetailRecord
            {
                Machine = "MMAPI110",
                PanelName = "PANEL_ISOLATED_META",
                LogTime = "2026-11-30 09:00:00",
                TestResult = "OK",
                OtpDefectCode = "[OTP-XYLV-OK]",
                Parameters = [new MesParameterRow(1, "XYLV", "White_Lv", "330", ">= 300.000", "OK", MesEvaluationStatus.Ok)],
                WorkStation = "WS_RUN0",
                AoiResult = "NG",
                AoiDefectCode = "MFFFO",
                AoiTaktTime = 1.25,
                OtpTotalTimeMs = 450,
                AoiAbnormalKind = AoiAbnormalKind.PicAbnormal,
                AoiDefects = [],
                HasUnloadAoiData = true
            };

            var run1NgNoPoints = new MesPanelDetailRecord
            {
                Machine = "MMAPI110",
                PanelName = "PANEL_ISOLATED_META",
                LogTime = "2026-11-30 09:05:00",
                TestResult = "OK",
                OtpDefectCode = "[OTP-XYLV-OK]",
                Parameters = [new MesParameterRow(1, "XYLV", "White_Lv", "335", ">= 300.000", "OK", MesEvaluationStatus.Ok)],
                WorkStation = string.Empty,
                AoiResult = "NG",
                AoiDefectCode = string.Empty,
                AoiTaktTime = null,
                OtpTotalTimeMs = null,
                AoiAbnormalKind = AoiAbnormalKind.None,
                AoiDefects = [],
                HasUnloadAoiData = true
            };

            var run2Ok = new MesPanelDetailRecord
            {
                Machine = "MMAPI110",
                PanelName = "PANEL_ISOLATED_META",
                LogTime = "2026-11-30 09:10:00",
                TestResult = "OK",
                OtpDefectCode = "[OTP-XYLV-OK]",
                Parameters = [new MesParameterRow(1, "XYLV", "White_Lv", "340", ">= 300.000", "OK", MesEvaluationStatus.Ok)],
                WorkStation = string.Empty,
                AoiResult = "OK",
                AoiDefectCode = string.Empty,
                AoiTaktTime = null,
                OtpTotalTimeMs = null,
                AoiAbnormalKind = AoiAbnormalKind.None,
                AoiDefects = [],
                HasUnloadAoiData = true
            };

            using var vm = CreateViewModel(item, [run0Abnormal, run1NgNoPoints, run2Ok]);

            Assert.Equal(2, vm.SelectedRunIndex);
            Assert.Equal("-", vm.AoiWorkStation);
            Assert.Equal("-", vm.TaktTimeDisplay);
            Assert.Equal(AoiAbnormalKind.None, vm.ActiveAbnormalKind);
            Assert.False(vm.HasAbnormalBadges);
            Assert.Equal("AOI OK — No optical defects reported", vm.SpatialEmptyStateMessage);

            vm.SelectedRunIndex = 1;

            Assert.Equal("-", vm.AoiWorkStation);
            Assert.Equal("-", vm.TaktTimeDisplay);
            Assert.Equal(AoiAbnormalKind.None, vm.ActiveAbnormalKind);
            Assert.Equal("No UnLoad spatial defect data available", vm.SpatialEmptyStateMessage);

            vm.SelectedRunIndex = 0;

            Assert.Equal("WS_RUN0", vm.AoiWorkStation);
            Assert.Equal("1.25s (OTP 450 ms)", vm.TaktTimeDisplay);
            Assert.Equal(AoiAbnormalKind.PicAbnormal, vm.ActiveAbnormalKind);
            Assert.True(vm.HasAbnormalBadges);
            Assert.Contains("MFFFO", vm.SpatialEmptyStateMessage, StringComparison.Ordinal);

            vm.SelectedRunIndex = 2;

            Assert.Equal(AoiAbnormalKind.None, vm.ActiveAbnormalKind);
            Assert.False(vm.HasAbnormalBadges);
            Assert.Equal("-", vm.AoiWorkStation);
            Assert.Equal("-", vm.TaktTimeDisplay);
            Assert.Equal("AOI OK — No optical defects reported", vm.SpatialEmptyStateMessage);
        });
    }

    [Fact]
    public async Task SingleRun_UnloadMetadataWithAoiOk_DoesNotLeakNgItemAoiData()
    {
        await WpfStaTestHelper.RunAsync(() =>
        {
            var point1 = CreatePoint(0.3f, 0.7f, defectCode: "MDBRP");
            DisplayRowViewModel item = CreateDisplayRow(
                panelName: "PANEL_SINGLE_UNLOAD_OK",
                otpErrors: ["XYLV"],
                aoiResult: "NG",
                aoiDefectCode: "MDBRP",
                aoiDefectGrade: "C",
                aoiDefects: [point1],
                workStation: "WS_OLD",
                aoiTaktTime: 4.0,
                otpTotalTimeMs: 700);

            var singleUnloadOk = new MesPanelDetailRecord
            {
                Machine = "MMAPI110",
                PanelName = "PANEL_SINGLE_UNLOAD_OK",
                LogTime = "2026-11-30 10:15:00",
                TestResult = "OK",
                OtpDefectCode = "[OTP-XYLV-OK]",
                Parameters = [new MesParameterRow(1, "XYLV", "White_Lv", "360", ">= 300.000", "OK", MesEvaluationStatus.Ok)],
                WorkStation = string.Empty,
                AoiResult = "OK",
                AoiDefectCode = string.Empty,
                AoiDefectGrade = string.Empty,
                AoiTaktTime = null,
                OtpTotalTimeMs = null,
                AoiDefects = [],
                HasUnloadAoiData = true
            };

            using var vm = CreateViewModel(item, [singleUnloadOk]);

            Assert.False(vm.IsMultiRun);
            Assert.Equal("OK", vm.AoiStatusText);
            Assert.Equal("#10B981", vm.AoiStatusForeground);
            Assert.Equal("OK", vm.OtpStatusText);
            Assert.Equal("#10B981", vm.OtpStatusForeground);
            Assert.Equal("-", vm.DefectCodes);
            Assert.Equal("-", vm.AoiWorkStation);
            Assert.Equal("-", vm.TaktTimeDisplay);
            Assert.Empty(vm.DefectRows);
            Assert.Equal("AOI OK — No optical defects reported", vm.SpatialEmptyStateMessage);
        });
    }

    [Fact]
    public async Task AsyncMesFallbackPayload_WithUnloadDefects_UpdatesSpatialMapAndDoesNotOverwriteWithNullEntry()
    {
        await WpfStaTestHelper.RunAsync(async () =>
        {
            var itemPoint = CreatePoint(0.1f, 0.1f, defectCode: "MDBRP");
            var loadedPoint = CreatePoint(0.7f, 0.7f, defectCode: "MDBRP");
            DisplayRowViewModel item = CreateDisplayRow(
                panelName: "PANEL_ASYNC_FALLBACK",
                otpErrors: [],
                aoiResult: "NG",
                aoiDefectCode: "MDBRP",
                aoiDefectGrade: "C",
                aoiDefects: [itemPoint]);

            var loadedRun0 = new MesPanelDetailRecord
            {
                Machine = "MMAPI110",
                PanelName = "PANEL_ASYNC_FALLBACK",
                LogTime = "2026-11-30 10:00:00",
                TestResult = "OK",
                OtpDefectCode = "[OTP-XYLV-OK]",
                AoiResult = "NG",
                AoiDefectCode = "MDBRP",
                AoiDefects = [itemPoint],
                HasUnloadAoiData = true
            };

            var loadedRun1 = new MesPanelDetailRecord
            {
                Machine = "MMAPI110",
                PanelName = "PANEL_ASYNC_FALLBACK",
                LogTime = "2026-11-30 10:05:00",
                TestResult = "OK",
                OtpDefectCode = "[OTP-XYLV-OK]",
                AoiResult = "NG",
                AoiDefectCode = "MDBRP",
                AoiDefects = [loadedPoint],
                HasUnloadAoiData = true
            };

            var loadingFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var vm = CreateViewModel(
                item,
                [],
                mesFallbackLoaderAsync: async (row, ct) =>
                {
                    await Task.Yield();
                    return new MesDetailLoadPayload(row, [loadedRun0, loadedRun1], @"C:\Logs\MES_1.log");
                });

            vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(MesDetailViewModel.IsMesLoading) && !vm.IsMesLoading)
                {
                    loadingFinished.TrySetResult();
                }
            };

            if (!vm.IsMesLoading)
            {
                loadingFinished.TrySetResult();
            }

            await loadingFinished.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(vm.IsMultiRun);
            Assert.Equal(1, vm.SelectedRunIndex);
            AoiDefectRowViewModel activeRow = Assert.Single(vm.DefectRows);
            Assert.Equal(0.7f, activeRow.Point.NormX);
            Assert.Equal(0.7f, activeRow.Point.NormY);
        });
    }

    [Fact]
    public async Task AsyncMesFallbackPayload_MultiRunWithResetSpatialSelectionFalse_PreservesMatchingSelectedDefectRow()
    {
        await WpfStaTestHelper.RunAsync(async () =>
        {
            var matchingPoint = CreatePoint(0.65f, 0.45f, defectCode: "MDBRP", defectGrade: "C", sizeRealMm: 1.4f);
            DisplayRowViewModel item = CreateDisplayRow(
                panelName: "PANEL_MULTI_PRESERVE_PIN",
                otpErrors: [],
                aoiResult: "NG",
                aoiDefectCode: "MDBRP",
                aoiDefectGrade: "C",
                aoiDefects: [matchingPoint]);

            var loadedRun0 = new MesPanelDetailRecord
            {
                Machine = "MMAPI110",
                PanelName = "PANEL_MULTI_PRESERVE_PIN",
                LogTime = "2026-11-30 10:00:00",
                TestResult = "OK",
                OtpDefectCode = "[OTP-XYLV-OK]",
                AoiResult = "OK",
                AoiDefectCode = string.Empty,
                AoiDefectGrade = string.Empty,
                AoiDefects = [],
                HasUnloadAoiData = true
            };

            var loadedRun1 = new MesPanelDetailRecord
            {
                Machine = "MMAPI110",
                PanelName = "PANEL_MULTI_PRESERVE_PIN",
                LogTime = "2026-11-30 10:05:00",
                TestResult = "OK",
                OtpDefectCode = "[OTP-XYLV-OK]",
                AoiResult = "NG",
                AoiDefectCode = "MDBRP",
                AoiDefectGrade = "A",
                AoiDefects = [matchingPoint],
                HasUnloadAoiData = true
            };

            var releaseFallback = new TaskCompletionSource<MesDetailLoadPayload?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var loadingFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            using var vm = CreateViewModel(
                item,
                [],
                mesFallbackLoaderAsync: (row, ct) => releaseFallback.Task);

            AoiDefectRowViewModel initialSelected = Assert.Single(vm.DefectRows);
            vm.SelectedDefectRow = initialSelected;

            var observedAoiStatusTexts = new List<string>();
            var observedSelectedDefectRows = new List<AoiDefectRowViewModel?>();
            vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(MesDetailViewModel.AoiStatusText))
                {
                    observedAoiStatusTexts.Add(vm.AoiStatusText);
                }
                else if (e.PropertyName == nameof(MesDetailViewModel.SelectedDefectRow))
                {
                    observedSelectedDefectRows.Add(vm.SelectedDefectRow);
                }
                else if (e.PropertyName == nameof(MesDetailViewModel.IsMesLoading) && !vm.IsMesLoading)
                {
                    loadingFinished.TrySetResult();
                }
            };

            releaseFallback.SetResult(new MesDetailLoadPayload(item, [loadedRun0, loadedRun1], @"C:\Logs\MES_1.log"));
            await loadingFinished.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(vm.IsMultiRun);
            Assert.Equal(1, vm.SelectedRunIndex);
            Assert.NotNull(vm.SelectedDefectRow);
            Assert.Equal(matchingPoint, vm.SelectedDefectRow!.Point);
            Assert.DoesNotContain(null, observedSelectedDefectRows);
            Assert.DoesNotContain(vm.Localization.Get("MesDetail_AoiPending"), observedAoiStatusTexts);
            Assert.Equal(["NG (亮点 / A)"], observedAoiStatusTexts);

            // Also verify details.Count == 0 still applies MesDetail_AoiPending cleanly when item has no AOI status.
            DisplayRowViewModel pendingItem = CreateDisplayRow(
                panelName: "PANEL_EMPTY_PENDING",
                otpErrors: [],
                aoiResult: string.Empty,
                aoiDefectCode: string.Empty,
                aoiDefectGrade: string.Empty,
                aoiDefects: []);
            using var pendingVm = CreateViewModel(pendingItem, []);
            Assert.Equal(pendingVm.Localization.Get("MesDetail_AoiPending"), pendingVm.AoiStatusText);
        });
    }

    [Fact]
    public async Task SingleRun_Tier3MesLogWithEmptyOtpFields_FallsBackToItemOtpStatus()
    {
        await WpfStaTestHelper.RunAsync(() =>
        {
            DisplayRowViewModel item = CreateDisplayRow(
                panelName: "PANEL_SPARSE_T3",
                otpErrors: ["XYLV"],
                aoiResult: "OK",
                aoiDefectCode: string.Empty,
                aoiDefectGrade: string.Empty,
                aoiDefects: []);

            var sparseEntry = new MesPanelDetailRecord
            {
                Machine = "MMAPI110",
                PanelName = "PANEL_SPARSE_T3",
                LogTime = "2026-11-30 10:20:00",
                TestResult = string.Empty,
                OtpDefectCode = string.Empty,
                Parameters = [],
                HasUnloadAoiData = false
            };

            using var vm = CreateViewModel(item, [sparseEntry]);

            Assert.False(vm.IsMultiRun);
            Assert.Equal("NG (XYLV)", vm.OtpStatusText);
            Assert.Equal("#EF4444", vm.OtpStatusForeground);
            Assert.Equal("XYLV", vm.DefectCodes);
        });
    }

    [Fact]
    public async Task MultiRun_ParameterNgAndExplicitTestResultNg_IsolatePerRunWithoutLeaking()
    {
        await WpfStaTestHelper.RunAsync(() =>
        {
            DisplayRowViewModel item = CreateDisplayRow(
                panelName: "PANEL_OTP_VARIANTS",
                otpErrors: ["XYLV"],
                aoiResult: "OK",
                aoiDefectCode: string.Empty,
                aoiDefectGrade: string.Empty,
                aoiDefects: []);

            var run0FailToken = new MesPanelDetailRecord
            {
                Machine = "MMAPI110",
                PanelName = "PANEL_OTP_VARIANTS",
                LogTime = "2026-11-30 10:00:00",
                TestResult = "FAIL",
                OtpDefectCode = string.Empty,
                Parameters = [],
                AoiResult = "OK",
                HasUnloadAoiData = true
            };

            var run1ParamNg = new MesPanelDetailRecord
            {
                Machine = "MMAPI110",
                PanelName = "PANEL_OTP_VARIANTS",
                LogTime = "2026-11-30 10:01:00",
                TestResult = string.Empty,
                OtpDefectCode = string.Empty,
                Parameters = [new MesParameterRow(1, "XYLV", "White_Lv", "240", ">= 300.000", "NG", MesEvaluationStatus.Ng)],
                AoiResult = "OK",
                HasUnloadAoiData = true
            };

            var run2Ok = new MesPanelDetailRecord
            {
                Machine = "MMAPI110",
                PanelName = "PANEL_OTP_VARIANTS",
                LogTime = "2026-11-30 10:02:00",
                TestResult = "OK",
                OtpDefectCode = "[OTP-XYLV-OK]",
                Parameters = [new MesParameterRow(1, "XYLV", "White_Lv", "340", ">= 300.000", "OK", MesEvaluationStatus.Ok)],
                AoiResult = "OK",
                HasUnloadAoiData = true
            };

            using var vm = CreateViewModel(item, [run0FailToken, run1ParamNg, run2Ok]);

            Assert.Equal("OK", vm.OtpStatusText);
            Assert.Equal("#10B981", vm.OtpStatusForeground);

            vm.SelectedRunIndex = 0;
            Assert.Equal("NG", vm.OtpStatusText);
            Assert.Equal("#EF4444", vm.OtpStatusForeground);

            vm.SelectedRunIndex = 1;
            Assert.Equal("NG (White_Lv)", vm.OtpStatusText);
            Assert.Equal("#EF4444", vm.OtpStatusForeground);
            Assert.Equal("White_Lv", vm.DefectCodes);

            vm.SelectedRunIndex = 2;
            Assert.Equal("OK", vm.OtpStatusText);
            Assert.Equal("#10B981", vm.OtpStatusForeground);
            Assert.Equal("-", vm.DefectCodes);
        });
    }

    [Fact]
    public async Task AoiSpatialPalette_BuildSortedDefectRows_PureOverloadMatchesDisplayRowAndResolvesAbnormal()
    {
        await WpfStaTestHelper.RunAsync(() =>
        {
            var smallPoint = CreatePoint(0.2f, 0.2f, defectCode: "MDBRP", sizeRealMm: 0.5f, areaRealMm2: 0.25f);
            var largePoint = CreatePoint(0.7f, 0.7f, defectCode: "MDBRP", sizeRealMm: 2.0f, areaRealMm2: 4.0f);
            var dict = new AoiDefectDictionaryService();
            var loc = new LocalizationService("en");

            IReadOnlyList<AoiDefectRowViewModel> pureRows = AoiSpatialPalette.BuildSortedDefectRows(
                source: "MMAPI110",
                defects: [smallPoint, largePoint],
                itemAbnormalKind: AoiAbnormalKind.None,
                fallbackDefectCode: "MDBRP",
                defectDictionary: dict,
                localization: loc,
                out AoiAbnormalKind pureAbnormal);

            Assert.Equal(AoiAbnormalKind.None, pureAbnormal);
            Assert.Equal(2, pureRows.Count);
            Assert.Equal(2.0f, pureRows[0].Point.SizeRealMm);
            Assert.Equal(0.5f, pureRows[1].Point.SizeRealMm);

            DisplayRowViewModel item = CreateDisplayRow(
                panelName: "PANEL_OVERLOAD",
                otpErrors: [],
                aoiResult: "NG",
                aoiDefectCode: "MDBRP",
                aoiDefectGrade: "C",
                aoiDefects: [smallPoint, largePoint]);

            IReadOnlyList<AoiDefectRowViewModel> itemRows = AoiSpatialPalette.BuildSortedDefectRows(
                item,
                overrideDefectCode: null,
                dict,
                loc,
                out AoiAbnormalKind itemAbnormal);

            Assert.Equal(pureAbnormal, itemAbnormal);
            Assert.Equal(pureRows.Count, itemRows.Count);
            Assert.Equal(pureRows[0].Point, itemRows[0].Point);
            Assert.Equal(pureRows[1].Point, itemRows[1].Point);

            IReadOnlyList<AoiDefectRowViewModel> abnormalRows = AoiSpatialPalette.BuildSortedDefectRows(
                source: "MMAPI110",
                defects: [smallPoint],
                itemAbnormalKind: AoiAbnormalKind.None,
                fallbackDefectCode: "MFFFO",
                defectDictionary: dict,
                localization: loc,
                out AoiAbnormalKind resolvedAbnormal);

            Assert.Equal(AoiAbnormalKind.PicAbnormal, resolvedAbnormal);
            Assert.Empty(abnormalRows);
        });
    }

    [Fact]
    public async Task MultiRun_Tier3MesLogFallbackWithoutUnloadAoiData_PreservesItemAoiMapOnLatestRunOnly()
    {
        await WpfStaTestHelper.RunAsync(async () =>
        {
            var defectPoint = CreatePoint(0.45f, 0.55f, defectCode: "MDBRP", defectGrade: "A", sizeRealMm: 1.5f);
            DisplayRowViewModel item = CreateDisplayRow(
                panelName: "PANEL_T3_MULTIRUN_AOI",
                otpErrors: [],
                aoiResult: "NG",
                aoiDefectCode: "MDBRP",
                aoiDefectGrade: "A",
                aoiDefects: [defectPoint],
                workStation: "AOI-9");

            var run0MesOnly = new MesPanelDetailRecord
            {
                Machine = "MMAPI110",
                PanelName = "PANEL_T3_MULTIRUN_AOI",
                LogTime = "2026-11-30 10:00:00",
                TestResult = "NG",
                OtpDefectCode = "[OTP-XYLV-NG]",
                Parameters = [new MesParameterRow(1, "XYLV", "White_Lv", "240", ">= 300.000", "NG", MesEvaluationStatus.Ng)],
                HasUnloadAoiData = false
            };

            var run1MesOnly = new MesPanelDetailRecord
            {
                Machine = "MMAPI110",
                PanelName = "PANEL_T3_MULTIRUN_AOI",
                LogTime = "2026-11-30 10:05:00",
                TestResult = "OK",
                OtpDefectCode = "[OTP-XYLV-OK]",
                Parameters = [new MesParameterRow(1, "XYLV", "White_Lv", "350", ">= 300.000", "OK", MesEvaluationStatus.Ok)],
                HasUnloadAoiData = false
            };

            var releaseFallback = new TaskCompletionSource<MesDetailLoadPayload?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var loadingFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            using var vm = CreateViewModel(
                item,
                [],
                mesFallbackLoaderAsync: (_, _) => releaseFallback.Task);

            AoiDefectRowViewModel initialSelected = Assert.Single(vm.DefectRows);
            vm.SelectedDefectRow = initialSelected;
            vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(MesDetailViewModel.IsMesLoading) && !vm.IsMesLoading)
                {
                    loadingFinished.TrySetResult();
                }
            };

            releaseFallback.SetResult(new MesDetailLoadPayload(item, [run0MesOnly, run1MesOnly], @"C:\Logs\MES_1.log"));
            await loadingFinished.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(vm.IsMultiRun);
            Assert.Equal(1, vm.SelectedRunIndex);
            Assert.StartsWith("NG", vm.AoiStatusText, StringComparison.Ordinal);
            Assert.Equal("AOI-9", vm.AoiWorkStation);
            Assert.Single(vm.DefectRows);
            Assert.NotNull(vm.SelectedDefectRow);
            Assert.Equal(defectPoint, vm.SelectedDefectRow!.Point);

            // Older historical MES run must NOT falsely inherit the latest run's AOI defect map.
            vm.SelectedRunIndex = 0;
            Assert.Empty(vm.DefectRows);
            Assert.Equal("-", vm.AoiWorkStation);

            // Returning to latest run restores the panel's AOI fallback data.
            vm.SelectedRunIndex = 1;
            Assert.StartsWith("NG", vm.AoiStatusText, StringComparison.Ordinal);
            Assert.Single(vm.DefectRows);
        });
    }
}
