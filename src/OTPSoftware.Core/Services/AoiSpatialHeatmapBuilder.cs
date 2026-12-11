using OTPSoftware.Core.Display;
using OTPSoftware.Core.Interfaces;
using OTPSoftware.Core.Models;

namespace OTPSoftware.Core.Services;

/// <summary>
/// Pure spatial aggregation service that bins panel <see cref="AoiDefectPoint"/> coordinates onto a
/// clamped <c>32x18</c> shift heatmap grid, tracks distinct panels per cell with zero per-panel
/// allocation overhead, caps scatter overlays at 8,000 points, and filters/ranks panels by region.
/// </summary>
public sealed class AoiSpatialHeatmapBuilder
{
    public const int DefaultColumns = 32;
    public const int DefaultRows = 18;
    public const int MaxScatterPoints = 8000;
    public const int DefaultTopPanelsMaxCount = 200;
    internal const double RoiCoordinateTolerance = 0.02;
    private const double MinValidNormalizedCoordinate = -RoiCoordinateTolerance;
    private const double MaxValidNormalizedCoordinate = 1.0 + RoiCoordinateTolerance;

    private readonly IAoiDefectDictionaryService _defectDictionary;

    public AoiSpatialHeatmapBuilder(IAoiDefectDictionaryService? defectDictionary = null)
    {
        _defectDictionary = defectDictionary ?? AoiDefectDictionaryService.Default;
    }

    public static AoiHeatmapPanelSnapshot[] CreateSnapshots(IReadOnlyList<DisplayRowViewModel>? items)
    {
        if (items is null || items.Count == 0)
            return [];

        var snapshots = new AoiHeatmapPanelSnapshot[items.Count];
        int count = 0;
        for (int i = 0; i < items.Count; i++)
        {
            var row = items[i];
            if (row is not null)
            {
                snapshots[count++] = AoiHeatmapPanelSnapshot.FromRow(row);
            }
        }

        if (count == snapshots.Length)
            return snapshots;

        Array.Resize(ref snapshots, count);
        return snapshots;
    }

    public AoiSpatialHeatmapResult Build(
        IReadOnlyList<DisplayRowViewModel> items,
        AoiHeatmapFilterSpec? filter = null,
        int columns = DefaultColumns,
        int rows = DefaultRows) =>
        Build(CreateSnapshots(items), filter, columns, rows);

    public AoiSpatialHeatmapResult Build(
        IReadOnlyList<AoiHeatmapPanelSnapshot> items,
        AoiHeatmapFilterSpec? filter = null,
        int columns = DefaultColumns,
        int rows = DefaultRows) =>
        BuildInternal(DeduplicatePhysicalPanels(items), filter, columns, rows);

    internal IReadOnlyList<AoiHeatmapPanelSnapshot> DeduplicatePanels(IReadOnlyList<AoiHeatmapPanelSnapshot>? items) =>
        DeduplicatePhysicalPanels(items);

    internal AoiSpatialHeatmapResult BuildDeduped(
        IReadOnlyList<AoiHeatmapPanelSnapshot> dedupedItems,
        AoiHeatmapFilterSpec? filter = null,
        int columns = DefaultColumns,
        int rows = DefaultRows) =>
        BuildInternal(dedupedItems, filter, columns, rows);

    private AoiSpatialHeatmapResult BuildInternal(
        IReadOnlyList<AoiHeatmapPanelSnapshot> deduped,
        AoiHeatmapFilterSpec? filter,
        int columns,
        int rows)
    {
        int safeColumns = Math.Max(1, columns);
        int safeRows = Math.Max(1, rows);
        int cellCount = checked(safeColumns * safeRows);

        var parsedFilter = ParsedFilter.From(filter);
        var orderedPanels = CreateChronologicalPanelOrder(deduped);
        int totalInputPanels = orderedPanels.Count;

        int[] defectCounts = new int[cellCount];
        int[] panelCounts = new int[cellCount];
        int[] lastSeenPanelIndex = new int[cellCount];
        Array.Fill(lastSeenPanelIndex, -1);

        var cellMesCounts = new Dictionary<string, FrequencyEntry>?[cellCount];
        var cellCodeCounts = new Dictionary<string, FrequencyEntry>?[cellCount];
        var scatterRing = new AoiHeatmapScatterPoint[MaxScatterPoints];
        long totalScatterSeen = 0;

        var machines = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var workStations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cameras = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var mesBelongs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var defectCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var defectNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var picNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        int plottedPanels = 0;
        int totalPlottedDefects = 0;
        int picAbnormalCount = 0;
        int algAbnormalCount = 0;
        string? singlePicMachine = null;
        bool picMachineAmbiguous = false;
        string? singleAlgMachine = null;
        bool algMachineAmbiguous = false;

        for (int panelIdx = 0; panelIdx < orderedPanels.Count; panelIdx++)
        {
            var panel = orderedPanels[panelIdx];

            string machine = TrimOrEmpty(panel.Source);
            if (machine.Length > 0)
                machines.Add(machine);

            string workStation = TrimOrEmpty(panel.AoiWorkStation);
            if (workStation.Length > 0)
                workStations.Add(workStation);

            bool panelMatches = parsedFilter.MatchesMachine(machine) && parsedFilter.MatchesWorkStation(workStation);
            var abnormalKind = ResolveAbnormalKind(in panel);

            if (abnormalKind != AoiAbnormalKind.None)
            {
                if (panelMatches && parsedFilter.MatchesAbnormal(abnormalKind, panel.AoiDefectCode, _defectDictionary, panel.Source))
                {
                    if (abnormalKind == AoiAbnormalKind.PicAbnormal)
                    {
                        picAbnormalCount++;
                        UpdateSingleAbnormalMachine(machine, ref singlePicMachine, ref picMachineAmbiguous);
                    }
                    else
                    {
                        algAbnormalCount++;
                        UpdateSingleAbnormalMachine(machine, ref singleAlgMachine, ref algMachineAmbiguous);
                    }
                }
                continue;
            }

            var defects = panel.AoiDefects;
            if (defects is null || defects.Count == 0)
                continue;

            bool panelPlotted = false;
            string panelName = panel.PanelName ?? string.Empty;

            for (int i = 0; i < defects.Count; i++)
            {
                var point = defects[i];
                var meta = _defectDictionary.Classify(panel.Source, point, panel.AoiDefectCode);

                string camera = TrimOrEmpty(point.CameraName);
                string picName = TrimOrEmpty(point.PicName);
                string defectCode = !string.IsNullOrWhiteSpace(meta.Code)
                    ? meta.Code.Trim()
                    : TrimOrEmpty(point.DefectCode);
                string defectName = !string.IsNullOrWhiteSpace(meta.Name)
                    ? meta.Name.Trim()
                    : defectCode;
                string mesBelong = !string.IsNullOrWhiteSpace(meta.MesBelong)
                    ? meta.MesBelong.Trim()
                    : "Other";

                if (meta.AbnormalKind == AoiAbnormalKind.None)
                {
                    if (camera.Length > 0) cameras.Add(camera);
                    if (mesBelong.Length > 0) mesBelongs.Add(mesBelong);
                    if (defectCode.Length > 0) defectCodes.Add(defectCode);
                    if (defectName.Length > 0) defectNames.Add(defectName);
                    if (picName.Length > 0) picNames.Add(picName);
                }

                if (!panelMatches || meta.AbnormalKind != AoiAbnormalKind.None)
                    continue;

                if (!parsedFilter.MatchesDefect(camera, mesBelong, defectCode, defectName, picName))
                    continue;

                if (!TryMapToCell(
                        point.NormX,
                        point.NormY,
                        safeColumns,
                        safeRows,
                        out double clampedX,
                        out double clampedY,
                        out int col,
                        out int rowIdx))
                {
                    continue;
                }

                int cellIndex = rowIdx * safeColumns + col;
                defectCounts[cellIndex]++;
                if (lastSeenPanelIndex[cellIndex] != panelIdx)
                {
                    lastSeenPanelIndex[cellIndex] = panelIdx;
                    panelCounts[cellIndex]++;
                }

                IncrementFrequency(ref cellMesCounts[cellIndex], mesBelong, meta.PriorityRank, StringComparer.OrdinalIgnoreCase);
                if (defectCode.Length > 0)
                {
                    IncrementFrequency(ref cellCodeCounts[cellIndex], defectCode, meta.PriorityRank, StringComparer.OrdinalIgnoreCase);
                }

                panelPlotted = true;
                totalPlottedDefects++;

                scatterRing[totalScatterSeen % MaxScatterPoints] = new AoiHeatmapScatterPoint
                {
                    NormX = (float)clampedX,
                    NormY = (float)clampedY,
                    MesBelong = mesBelong,
                    DefectCode = defectCode,
                    PanelName = panelName
                };
                totalScatterSeen++;
            }

            if (panelPlotted)
                plottedPanels++;
        }

        int scatterCount = (int)Math.Min(totalScatterSeen, MaxScatterPoints);
        var scatterPoints = new List<AoiHeatmapScatterPoint>(scatterCount);
        if (scatterCount > 0)
        {
            int startSlot = totalScatterSeen > MaxScatterPoints
                ? (int)(totalScatterSeen % MaxScatterPoints)
                : 0;
            for (int i = 0; i < scatterCount; i++)
            {
                scatterPoints.Add(scatterRing[(startSlot + i) % MaxScatterPoints]);
            }
        }

        var cells = new AoiHeatmapCell[cellCount];
        int maxCellPanelCount = 0;
        int hotspotCellCount = 0;

        for (int r = 0; r < safeRows; r++)
        {
            double top = (double)r / safeRows;
            double bottom = (double)(r + 1) / safeRows;

            for (int c = 0; c < safeColumns; c++)
            {
                int idx = r * safeColumns + c;
                int panelCount = panelCounts[idx];
                bool isHotspot = panelCount >= parsedFilter.HotspotPanelThreshold;

                if (panelCount > maxCellPanelCount)
                    maxCellPanelCount = panelCount;

                if (isHotspot)
                    hotspotCellCount++;

                cells[idx] = new AoiHeatmapCell
                {
                    Col = c,
                    Row = r,
                    NormalizedBounds = new NormalizedRect(
                        (double)c / safeColumns,
                        top,
                        (double)(c + 1) / safeColumns,
                        bottom),
                    DefectCount = defectCounts[idx],
                    PanelCount = panelCount,
                    DominantMesBelong = SelectDominantKey(cellMesCounts[idx]),
                    TopDefectCode = SelectDominantKey(cellCodeCounts[idx]),
                    IsHotspot = isHotspot
                };
            }
        }

        return new AoiSpatialHeatmapResult
        {
            Columns = safeColumns,
            Rows = safeRows,
            Cells = cells,
            ScatterPoints = scatterPoints,
            TotalInputPanels = totalInputPanels,
            PlottedPanels = plottedPanels,
            TotalPlottedDefects = totalPlottedDefects,
            PicAbnormalCount = picAbnormalCount,
            AlgAbnormalCount = algAbnormalCount,
            SinglePicAbnormalMachine = picAbnormalCount > 0 && !picMachineAmbiguous ? singlePicMachine : null,
            SingleAlgAbnormalMachine = algAbnormalCount > 0 && !algMachineAmbiguous ? singleAlgMachine : null,
            MaxCellPanelCount = maxCellPanelCount,
            HotspotCellCount = hotspotCellCount,
            Machines = SortOptions(machines),
            WorkStations = SortOptions(workStations),
            Cameras = SortOptions(cameras),
            MesBelongs = SortOptions(mesBelongs),
            DefectCodes = SortOptions(defectCodes),
            DefectNames = SortOptions(defectNames),
            PicNames = SortOptions(picNames)
        };
    }

    public IReadOnlyList<AoiHeatmapPanelHit> FilterPanelsByRegion(
        IReadOnlyList<DisplayRowViewModel> items,
        AoiHeatmapFilterSpec? filter,
        NormalizedRect region,
        int maxCount = DefaultTopPanelsMaxCount,
        int columns = DefaultColumns,
        int rows = DefaultRows) =>
        FilterPanelsByRegionWithTotal(items, filter, region, maxCount, columns, rows).Hits;

    public IReadOnlyList<AoiHeatmapPanelHit> FilterPanelsByRegion(
        IReadOnlyList<AoiHeatmapPanelSnapshot> items,
        AoiHeatmapFilterSpec? filter,
        NormalizedRect region,
        int maxCount = DefaultTopPanelsMaxCount,
        int columns = DefaultColumns,
        int rows = DefaultRows) =>
        FilterPanelsByRegionWithTotal(items, filter, region, maxCount, columns, rows).Hits;

    public AoiHeatmapPanelMatchResult FilterPanelsByRegionWithTotal(
        IReadOnlyList<DisplayRowViewModel> items,
        AoiHeatmapFilterSpec? filter,
        NormalizedRect region,
        int maxCount = DefaultTopPanelsMaxCount,
        int columns = DefaultColumns,
        int rows = DefaultRows) =>
        FilterPanelsByRegionWithTotal(CreateSnapshots(items), filter, region, maxCount, columns, rows);

    public AoiHeatmapPanelMatchResult FilterPanelsByRegionWithTotal(
        IReadOnlyList<AoiHeatmapPanelSnapshot> items,
        AoiHeatmapFilterSpec? filter,
        NormalizedRect region,
        int maxCount = DefaultTopPanelsMaxCount,
        int columns = DefaultColumns,
        int rows = DefaultRows)
    {
        if (maxCount <= 0 || columns <= 0 || rows <= 0)
            return AoiHeatmapPanelMatchResult.Empty;

        return FilterPanelsInternal(
            items,
            filter,
            region,
            targetCol: null,
            targetRow: null,
            columns: columns,
            rows: rows,
            maxCount: maxCount,
            alreadyDeduped: false);
    }

    internal AoiHeatmapPanelMatchResult FilterPanelsByRegionWithTotalDeduped(
        IReadOnlyList<AoiHeatmapPanelSnapshot> dedupedItems,
        AoiHeatmapFilterSpec? filter,
        NormalizedRect region,
        int maxCount = DefaultTopPanelsMaxCount,
        int columns = DefaultColumns,
        int rows = DefaultRows)
    {
        if (maxCount <= 0 || columns <= 0 || rows <= 0)
            return AoiHeatmapPanelMatchResult.Empty;

        return FilterPanelsInternal(
            dedupedItems,
            filter,
            region,
            targetCol: null,
            targetRow: null,
            columns: columns,
            rows: rows,
            maxCount: maxCount,
            alreadyDeduped: true);
    }

    public IReadOnlyList<AoiHeatmapPanelHit> FilterPanelsByCell(
        IReadOnlyList<DisplayRowViewModel>? items,
        AoiHeatmapFilterSpec? filter,
        int targetCol,
        int targetRow,
        int columns = DefaultColumns,
        int rows = DefaultRows,
        int maxCount = DefaultTopPanelsMaxCount) =>
        FilterPanelsByCellWithTotal(items, filter, targetCol, targetRow, columns, rows, maxCount).Hits;

    public IReadOnlyList<AoiHeatmapPanelHit> FilterPanelsByCell(
        IReadOnlyList<AoiHeatmapPanelSnapshot>? items,
        AoiHeatmapFilterSpec? filter,
        int targetCol,
        int targetRow,
        int columns = DefaultColumns,
        int rows = DefaultRows,
        int maxCount = DefaultTopPanelsMaxCount) =>
        FilterPanelsByCellWithTotal(items, filter, targetCol, targetRow, columns, rows, maxCount).Hits;

    public AoiHeatmapPanelMatchResult FilterPanelsByCellWithTotal(
        IReadOnlyList<DisplayRowViewModel>? items,
        AoiHeatmapFilterSpec? filter,
        int targetCol,
        int targetRow,
        int columns = DefaultColumns,
        int rows = DefaultRows,
        int maxCount = DefaultTopPanelsMaxCount) =>
        FilterPanelsByCellWithTotal(CreateSnapshots(items), filter, targetCol, targetRow, columns, rows, maxCount);

    public AoiHeatmapPanelMatchResult FilterPanelsByCellWithTotal(
        IReadOnlyList<AoiHeatmapPanelSnapshot>? items,
        AoiHeatmapFilterSpec? filter,
        int targetCol,
        int targetRow,
        int columns = DefaultColumns,
        int rows = DefaultRows,
        int maxCount = DefaultTopPanelsMaxCount)
    {
        if (columns <= 0 || rows <= 0 || maxCount <= 0 ||
            (uint)targetCol >= (uint)columns || (uint)targetRow >= (uint)rows)
        {
            return AoiHeatmapPanelMatchResult.Empty;
        }

        return FilterPanelsInternal(
            items,
            filter,
            region: null,
            targetCol: targetCol,
            targetRow: targetRow,
            columns: columns,
            rows: rows,
            maxCount: maxCount,
            alreadyDeduped: false);
    }

    internal AoiHeatmapPanelMatchResult FilterPanelsByCellWithTotalDeduped(
        IReadOnlyList<AoiHeatmapPanelSnapshot>? dedupedItems,
        AoiHeatmapFilterSpec? filter,
        int targetCol,
        int targetRow,
        int columns = DefaultColumns,
        int rows = DefaultRows,
        int maxCount = DefaultTopPanelsMaxCount)
    {
        if (columns <= 0 || rows <= 0 || maxCount <= 0 ||
            (uint)targetCol >= (uint)columns || (uint)targetRow >= (uint)rows)
        {
            return AoiHeatmapPanelMatchResult.Empty;
        }

        return FilterPanelsInternal(
            dedupedItems,
            filter,
            region: null,
            targetCol: targetCol,
            targetRow: targetRow,
            columns: columns,
            rows: rows,
            maxCount: maxCount,
            alreadyDeduped: true);
    }

    public IReadOnlyList<AoiHeatmapPanelHit> GetTopPanelsInFilter(
        IReadOnlyList<DisplayRowViewModel> items,
        AoiHeatmapFilterSpec? filter,
        int maxCount = DefaultTopPanelsMaxCount,
        int columns = DefaultColumns,
        int rows = DefaultRows) =>
        GetTopPanelsInFilterWithTotal(items, filter, maxCount, columns, rows).Hits;

    public IReadOnlyList<AoiHeatmapPanelHit> GetTopPanelsInFilter(
        IReadOnlyList<AoiHeatmapPanelSnapshot> items,
        AoiHeatmapFilterSpec? filter,
        int maxCount = DefaultTopPanelsMaxCount,
        int columns = DefaultColumns,
        int rows = DefaultRows) =>
        GetTopPanelsInFilterWithTotal(items, filter, maxCount, columns, rows).Hits;

    public AoiHeatmapPanelMatchResult GetTopPanelsInFilterWithTotal(
        IReadOnlyList<DisplayRowViewModel> items,
        AoiHeatmapFilterSpec? filter,
        int maxCount = DefaultTopPanelsMaxCount,
        int columns = DefaultColumns,
        int rows = DefaultRows) =>
        GetTopPanelsInFilterWithTotal(CreateSnapshots(items), filter, maxCount, columns, rows);

    public AoiHeatmapPanelMatchResult GetTopPanelsInFilterWithTotal(
        IReadOnlyList<AoiHeatmapPanelSnapshot> items,
        AoiHeatmapFilterSpec? filter,
        int maxCount = DefaultTopPanelsMaxCount,
        int columns = DefaultColumns,
        int rows = DefaultRows)
    {
        if (maxCount <= 0 || columns <= 0 || rows <= 0)
            return AoiHeatmapPanelMatchResult.Empty;

        return FilterPanelsInternal(
            items,
            filter,
            new NormalizedRect(0.0, 0.0, 1.0, 1.0),
            targetCol: null,
            targetRow: null,
            columns: columns,
            rows: rows,
            maxCount: maxCount,
            alreadyDeduped: false);
    }

    internal AoiHeatmapPanelMatchResult GetTopPanelsInFilterWithTotalDeduped(
        IReadOnlyList<AoiHeatmapPanelSnapshot> dedupedItems,
        AoiHeatmapFilterSpec? filter,
        int maxCount = DefaultTopPanelsMaxCount,
        int columns = DefaultColumns,
        int rows = DefaultRows)
    {
        if (maxCount <= 0 || columns <= 0 || rows <= 0)
            return AoiHeatmapPanelMatchResult.Empty;

        return FilterPanelsInternal(
            dedupedItems,
            filter,
            new NormalizedRect(0.0, 0.0, 1.0, 1.0),
            targetCol: null,
            targetRow: null,
            columns: columns,
            rows: rows,
            maxCount: maxCount,
            alreadyDeduped: true);
    }

    private AoiHeatmapPanelMatchResult FilterPanelsInternal(
        IReadOnlyList<AoiHeatmapPanelSnapshot>? items,
        AoiHeatmapFilterSpec? filter,
        NormalizedRect? region,
        int? targetCol,
        int? targetRow,
        int columns,
        int rows,
        int maxCount,
        bool alreadyDeduped)
    {
        if (items is null || items.Count == 0 || maxCount <= 0 || columns <= 0 || rows <= 0)
            return AoiHeatmapPanelMatchResult.Empty;

        IReadOnlyList<AoiHeatmapPanelSnapshot> deduped = alreadyDeduped
            ? items
            : DeduplicatePhysicalPanels(items);
        if (deduped.Count == 0)
            return AoiHeatmapPanelMatchResult.Empty;

        bool byCell = targetCol.HasValue && targetRow.HasValue;
        long totalCells = (long)columns * rows;
        if (totalCells > int.MaxValue - 63)
            return AoiHeatmapPanelMatchResult.Empty;

        int gridWords = (int)((totalCells + 63) / 64);
        ulong[]? rentedBitset = !byCell && gridWords > 128 ? new ulong[gridWords] : null;
        Span<ulong> cellBitset = !byCell
            ? (rentedBitset ?? stackalloc ulong[gridWords])
            : default;

        var parsedFilter = ParsedFilter.From(filter);
        var matched = new List<RankedPanelCandidate>();

        for (int panelIdx = 0; panelIdx < deduped.Count; panelIdx++)
        {
            var panel = deduped[panelIdx];

            if (!parsedFilter.MatchesMachine(TrimOrEmpty(panel.Source)))
                continue;

            if (!parsedFilter.MatchesWorkStation(TrimOrEmpty(panel.AoiWorkStation)))
                continue;

            if (ResolveAbnormalKind(in panel) != AoiAbnormalKind.None)
                continue;

            var defects = panel.AoiDefects;
            if (defects is null || defects.Count == 0)
                continue;

            if (!byCell)
            {
                cellBitset.Clear();
            }

            int hitsInRegion = 0;
            int matchedCellCount = byCell ? 1 : 0;
            FrequencyAccumulator codeCounts = default;
            FrequencyAccumulator mesCounts = default;

            for (int i = 0; i < defects.Count; i++)
            {
                var point = defects[i];
                var meta = _defectDictionary.Classify(panel.Source, point, panel.AoiDefectCode);
                if (meta.AbnormalKind != AoiAbnormalKind.None)
                    continue;

                string camera = TrimOrEmpty(point.CameraName);
                string picName = TrimOrEmpty(point.PicName);
                string defectCode = !string.IsNullOrWhiteSpace(meta.Code)
                    ? meta.Code.Trim()
                    : TrimOrEmpty(point.DefectCode);
                string defectName = !string.IsNullOrWhiteSpace(meta.Name)
                    ? meta.Name.Trim()
                    : defectCode;
                string mesBelong = !string.IsNullOrWhiteSpace(meta.MesBelong)
                    ? meta.MesBelong.Trim()
                    : "Other";

                if (!parsedFilter.MatchesDefect(camera, mesBelong, defectCode, defectName, picName))
                    continue;

                if (!TryMapToCell(
                        point.NormX,
                        point.NormY,
                        columns,
                        rows,
                        out double clampedX,
                        out double clampedY,
                        out int col,
                        out int rowIdx))
                {
                    continue;
                }

                if (byCell)
                {
                    if (col != targetCol!.Value || rowIdx != targetRow!.Value)
                        continue;
                }
                else
                {
                    if (region.HasValue && !region.Value.Contains(clampedX, clampedY))
                        continue;

                    int cellIndex = rowIdx * columns + col;
                    int wordIdx = cellIndex >> 6;
                    ulong mask = 1UL << (cellIndex & 63);
                    if ((cellBitset[wordIdx] & mask) == 0)
                    {
                        cellBitset[wordIdx] |= mask;
                        matchedCellCount++;
                    }
                }

                hitsInRegion++;

                mesCounts.Increment(mesBelong, meta.PriorityRank, StringComparer.OrdinalIgnoreCase);
                if (defectCode.Length > 0)
                {
                    codeCounts.Increment(defectCode, meta.PriorityRank, StringComparer.OrdinalIgnoreCase);
                }
            }

            if (hitsInRegion > 0)
            {
                matched.Add(new RankedPanelCandidate(
                    panelIdx,
                    panel.Timestamp ?? DateTime.MinValue,
                    panel.Row,
                    hitsInRegion,
                    matchedCellCount,
                    codeCounts.SelectDominantKey(),
                    mesCounts.SelectDominantKey()));
            }
        }

        if (matched.Count == 0)
            return AoiHeatmapPanelMatchResult.Empty;

        matched.Sort(parsedFilter.SortMode == AoiHeatmapSortMode.Latest
            ? CompareLatestPanelHits
            : CompareMostHitsPanelHits);

        int totalMatched = matched.Count;
        int count = Math.Min(maxCount, totalMatched);
        var result = new AoiHeatmapPanelHit[count];
        for (int i = 0; i < count; i++)
        {
            var winner = matched[i];
            result[i] = new AoiHeatmapPanelHit
            {
                Row = winner.Row,
                HitsInRegion = winner.HitsInRegion,
                MatchedCellCount = winner.MatchedCellCount,
                TopDefectCode = winner.TopDefectCode,
                TopMesBelong = winner.TopMesBelong
            };
        }

        return new AoiHeatmapPanelMatchResult(result, totalMatched);
    }

    private static int CompareMostHitsPanelHits(RankedPanelCandidate a, RankedPanelCandidate b)
    {
        int hitCmp = b.HitsInRegion.CompareTo(a.HitsInRegion);
        if (hitCmp != 0)
            return hitCmp;

        int timeCmp = b.Timestamp.CompareTo(a.Timestamp);
        if (timeCmp != 0)
            return timeCmp;

        return a.OriginalIndex.CompareTo(b.OriginalIndex);
    }

    private static int CompareLatestPanelHits(RankedPanelCandidate a, RankedPanelCandidate b)
    {
        int timeCmp = b.Timestamp.CompareTo(a.Timestamp);
        if (timeCmp != 0)
            return timeCmp;

        int hitCmp = b.HitsInRegion.CompareTo(a.HitsInRegion);
        if (hitCmp != 0)
            return hitCmp;

        return a.OriginalIndex.CompareTo(b.OriginalIndex);
    }

    private static void UpdateSingleAbnormalMachine(
        string machine,
        ref string? singleMachine,
        ref bool isAmbiguous)
    {
        if (isAmbiguous)
            return;

        if (machine.Length == 0)
        {
            singleMachine = null;
            isAmbiguous = true;
            return;
        }

        if (singleMachine is null)
        {
            singleMachine = machine;
        }
        else if (!string.Equals(singleMachine, machine, StringComparison.OrdinalIgnoreCase))
        {
            singleMachine = null;
            isAmbiguous = true;
        }
    }

    private AoiAbnormalKind ResolveAbnormalKind(in AoiHeatmapPanelSnapshot panel)
    {
        if (panel.AoiAbnormalKind != AoiAbnormalKind.None)
            return panel.AoiAbnormalKind;

        return _defectDictionary.ResolveAbnormalKind(panel.Source, panel.AoiDefectCode);
    }

    /// <summary>
    /// Validates finite normalized ROI coordinates within <c>[-0.02, 1.02]</c> and clamps them to <c>[0, 1]</c>.
    /// Shared across <see cref="UnloadLogParserService"/> and <see cref="AoiSpatialHeatmapBuilder"/>.
    /// </summary>
    internal static bool TryNormalizeRoiCoordinate(
        double rawNormX,
        double rawNormY,
        out double clampedX,
        out double clampedY)
    {
        if (!double.IsFinite(rawNormX) || !double.IsFinite(rawNormY) ||
            rawNormX < MinValidNormalizedCoordinate || rawNormX > MaxValidNormalizedCoordinate ||
            rawNormY < MinValidNormalizedCoordinate || rawNormY > MaxValidNormalizedCoordinate)
        {
            clampedX = 0.0;
            clampedY = 0.0;
            return false;
        }

        clampedX = Math.Clamp(rawNormX, 0.0, 1.0);
        clampedY = Math.Clamp(rawNormY, 0.0, 1.0);
        return true;
    }

    private static bool TryMapToCell(
        float rawX,
        float rawY,
        int columns,
        int rows,
        out double clampedX,
        out double clampedY,
        out int col,
        out int row)
    {
        if (columns <= 0 || rows <= 0 || !TryNormalizeRoiCoordinate(rawX, rawY, out clampedX, out clampedY))
        {
            clampedX = 0;
            clampedY = 0;
            col = 0;
            row = 0;
            return false;
        }

        col = Math.Clamp((int)Math.Floor(clampedX * columns), 0, columns - 1);
        row = Math.Clamp((int)Math.Floor(clampedY * rows), 0, rows - 1);
        return true;
    }

    private static void IncrementFrequency(
        ref Dictionary<string, FrequencyEntry>? counts,
        string key,
        int priorityRank,
        StringComparer comparer)
    {
        if (string.IsNullOrEmpty(key))
            return;

        counts ??= new Dictionary<string, FrequencyEntry>(comparer);
        if (counts.TryGetValue(key, out var existing))
        {
            counts[key] = new FrequencyEntry(
                existing.Count + 1,
                Math.Min(existing.BestPriorityRank, priorityRank));
        }
        else
        {
            counts[key] = new FrequencyEntry(1, priorityRank);
        }
    }

    private static string SelectDominantKey(Dictionary<string, FrequencyEntry>? counts)
    {
        if (counts is null || counts.Count == 0)
            return string.Empty;

        string bestKey = string.Empty;
        int bestCount = -1;
        int bestPriority = int.MaxValue;

        foreach (var (key, entry) in counts)
        {
            if (entry.Count > bestCount ||
                (entry.Count == bestCount &&
                 (entry.BestPriorityRank < bestPriority ||
                  (entry.BestPriorityRank == bestPriority &&
                   string.Compare(key, bestKey, StringComparison.OrdinalIgnoreCase) < 0))))
            {
                bestKey = key;
                bestCount = entry.Count;
                bestPriority = entry.BestPriorityRank;
            }
        }

        return bestKey;
    }

    private static string[] SortOptions(HashSet<string> values)
    {
        if (values.Count == 0)
            return [];

        var sorted = values.ToArray();
        Array.Sort(sorted, StringComparer.OrdinalIgnoreCase);
        return sorted;
    }

    private static string TrimOrEmpty(string? value) =>
        string.IsNullOrWhiteSpace(value) ? string.Empty : value.Trim();

    private static List<AoiHeatmapPanelSnapshot> DeduplicatePhysicalPanels(IReadOnlyList<AoiHeatmapPanelSnapshot>? items)
    {
        if (items is null || items.Count == 0)
            return [];

        var result = new List<AoiHeatmapPanelSnapshot>(items.Count);
        var seen = new Dictionary<PhysicalPanelKey, int>(items.Count, PhysicalPanelKeyComparer.Instance);

        for (int i = 0; i < items.Count; i++)
        {
            var panel = items[i];
            string panelName = TrimOrEmpty(panel.PanelName);
            if (panelName.Length == 0)
            {
                result.Add(panel);
                continue;
            }

            var key = new PhysicalPanelKey(TrimOrEmpty(panel.Source), panelName);
            if (seen.TryGetValue(key, out int existingIdx))
            {
                var existing = result[existingIdx];
                DateTime existingTs = existing.Timestamp ?? DateTime.MinValue;
                DateTime candidateTs = panel.Timestamp ?? DateTime.MinValue;

                bool replace =
                    (panel.HasAoiOrUnloadData && !existing.HasAoiOrUnloadData) ||
                    (panel.HasAoiOrUnloadData == existing.HasAoiOrUnloadData && candidateTs >= existingTs);
                if (replace)
                {
                    result[existingIdx] = panel;
                }
                continue;
            }

            seen[key] = result.Count;
            result.Add(panel);
        }

        return result;
    }

    private static IReadOnlyList<AoiHeatmapPanelSnapshot> CreateChronologicalPanelOrder(IReadOnlyList<AoiHeatmapPanelSnapshot> deduped)
    {
        if (deduped.Count <= 1)
            return deduped;

        var indexed = new (AoiHeatmapPanelSnapshot Panel, DateTime Timestamp, int Index)[deduped.Count];
        for (int i = 0; i < deduped.Count; i++)
        {
            var panel = deduped[i];
            indexed[i] = (panel, panel.Timestamp ?? DateTime.MinValue, i);
        }

        Array.Sort(indexed, static (a, b) =>
        {
            int tsCmp = a.Timestamp.CompareTo(b.Timestamp);
            return tsCmp != 0 ? tsCmp : a.Index.CompareTo(b.Index);
        });

        var sorted = new List<AoiHeatmapPanelSnapshot>(indexed.Length);
        for (int i = 0; i < indexed.Length; i++)
        {
            sorted.Add(indexed[i].Panel);
        }

        return sorted;
    }

    private readonly record struct PhysicalPanelKey(string Source, string PanelName);

    private sealed class PhysicalPanelKeyComparer : IEqualityComparer<PhysicalPanelKey>
    {
        internal static readonly PhysicalPanelKeyComparer Instance = new();

        public bool Equals(PhysicalPanelKey x, PhysicalPanelKey y) =>
            string.Equals(x.Source, y.Source, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(x.PanelName, y.PanelName, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode(PhysicalPanelKey obj)
        {
            var hc = new HashCode();
            hc.Add(obj.Source, StringComparer.OrdinalIgnoreCase);
            hc.Add(obj.PanelName, StringComparer.OrdinalIgnoreCase);
            return hc.ToHashCode();
        }
    }

    private readonly record struct FrequencyEntry(int Count, int BestPriorityRank);

    private struct FrequencyAccumulator
    {
        private string? _singleKey;
        private int _singleCount;
        private int _singleBestPriority;
        private Dictionary<string, FrequencyEntry>? _many;

        public void Increment(string key, int priorityRank, StringComparer comparer)
        {
            if (string.IsNullOrEmpty(key))
                return;

            if (_many is not null)
            {
                IncrementFrequency(ref _many, key, priorityRank, comparer);
                return;
            }

            if (_singleKey is null)
            {
                _singleKey = key;
                _singleCount = 1;
                _singleBestPriority = priorityRank;
                return;
            }

            if (comparer.Equals(_singleKey, key))
            {
                _singleCount++;
                _singleBestPriority = Math.Min(_singleBestPriority, priorityRank);
                return;
            }

            _many = new Dictionary<string, FrequencyEntry>(comparer);
            _many[_singleKey] = new FrequencyEntry(_singleCount, _singleBestPriority);
            _many[key] = new FrequencyEntry(1, priorityRank);
            _singleKey = null;
        }

        public readonly string SelectDominantKey() =>
            _many is not null
                ? AoiSpatialHeatmapBuilder.SelectDominantKey(_many)
                : (_singleKey ?? string.Empty);
    }

    private readonly record struct RankedPanelCandidate(
        int OriginalIndex,
        DateTime Timestamp,
        DisplayRowViewModel Row,
        int HitsInRegion,
        int MatchedCellCount,
        string TopDefectCode,
        string TopMesBelong);

    private readonly struct ParsedFilter
    {
        private readonly bool _hasMachine;
        private readonly string _machine;
        private readonly bool _hasWs;
        private readonly string _ws;
        private readonly bool _hasCam;
        private readonly string _cam;
        private readonly bool _hasMes;
        private readonly string _mes;
        private readonly bool _hasCode;
        private readonly string _code;
        private readonly bool _hasName;
        private readonly string _name;
        private readonly bool _hasPic;
        private readonly string _pic;

        public int HotspotPanelThreshold { get; }
        public AoiHeatmapSortMode SortMode { get; }

        private ParsedFilter(
            bool hasMachine, string machine,
            bool hasWs, string ws,
            bool hasCam, string cam,
            bool hasMes, string mes,
            bool hasCode, string code,
            bool hasName, string name,
            bool hasPic, string pic,
            int hotspotPanelThreshold,
            AoiHeatmapSortMode sortMode)
        {
            _hasMachine = hasMachine;
            _machine = machine;
            _hasWs = hasWs;
            _ws = ws;
            _hasCam = hasCam;
            _cam = cam;
            _hasMes = hasMes;
            _mes = mes;
            _hasCode = hasCode;
            _code = code;
            _hasName = hasName;
            _name = name;
            _hasPic = hasPic;
            _pic = pic;
            HotspotPanelThreshold = hotspotPanelThreshold;
            SortMode = sortMode;
        }

        public static ParsedFilter From(AoiHeatmapFilterSpec? filter)
        {
            if (filter is null)
                return new ParsedFilter(false, string.Empty, false, string.Empty, false, string.Empty, false, string.Empty, false, string.Empty, false, string.Empty, false, string.Empty, 3, AoiHeatmapSortMode.MostHits);

            bool hasMachine = !AoiHeatmapFilterSpec.IsUnfiltered(filter.Machine);
            bool hasWs = !AoiHeatmapFilterSpec.IsUnfiltered(filter.WorkStation);
            bool hasCam = !AoiHeatmapFilterSpec.IsUnfiltered(filter.CameraName);
            bool hasMes = !AoiHeatmapFilterSpec.IsUnfiltered(filter.MesBelong);
            bool hasCode = !AoiHeatmapFilterSpec.IsUnfiltered(filter.DefectCode);
            bool hasName = !AoiHeatmapFilterSpec.IsUnfiltered(filter.DefectName);
            bool hasPic = !AoiHeatmapFilterSpec.IsUnfiltered(filter.PicName);
            var sortMode = Enum.IsDefined(filter.SortMode) ? filter.SortMode : AoiHeatmapSortMode.MostHits;

            return new ParsedFilter(
                hasMachine, hasMachine ? filter.Machine.Trim() : string.Empty,
                hasWs, hasWs ? filter.WorkStation.Trim() : string.Empty,
                hasCam, hasCam ? filter.CameraName.Trim() : string.Empty,
                hasMes, hasMes ? filter.MesBelong.Trim() : string.Empty,
                hasCode, hasCode ? filter.DefectCode.Trim() : string.Empty,
                hasName, hasName ? filter.DefectName.Trim() : string.Empty,
                hasPic, hasPic ? filter.PicName.Trim() : string.Empty,
                Math.Max(1, filter.HotspotPanelThreshold),
                sortMode);
        }

        public bool MatchesMachine(string machine) =>
            !_hasMachine || string.Equals(machine, _machine, StringComparison.OrdinalIgnoreCase);

        public bool MatchesWorkStation(string workStation) =>
            !_hasWs || string.Equals(workStation, _ws, StringComparison.OrdinalIgnoreCase);

        public bool MatchesDefect(string camera, string mesBelong, string defectCode, string defectName, string picName)
        {
            if (_hasCam && !string.Equals(camera, _cam, StringComparison.OrdinalIgnoreCase))
                return false;
            if (_hasMes && !string.Equals(mesBelong, _mes, StringComparison.OrdinalIgnoreCase))
                return false;
            if (_hasCode && !string.Equals(defectCode, _code, StringComparison.OrdinalIgnoreCase))
                return false;
            if (_hasName && !string.Equals(defectName, _name, StringComparison.OrdinalIgnoreCase))
                return false;
            if (_hasPic && !string.Equals(picName, _pic, StringComparison.OrdinalIgnoreCase))
                return false;

            return true;
        }

        public bool MatchesAbnormal(
            AoiAbnormalKind abnormalKind,
            string? panelDefectCode,
            IAoiDefectDictionaryService dictionary,
            string? machine = null)
        {
            if (_hasCam || _hasPic)
                return false;

            if (_hasMes && !string.Equals(_mes, "Other", StringComparison.OrdinalIgnoreCase))
                return false;

            if (_hasCode)
            {
                string expectedCode = abnormalKind == AoiAbnormalKind.PicAbnormal
                    ? dictionary.GetPicAbnormalCode(machine)
                    : dictionary.GetAlgAbnormalCode(machine);

                bool matchesPanelCode = !string.IsNullOrWhiteSpace(panelDefectCode) &&
                    string.Equals(panelDefectCode.Trim(), _code, StringComparison.OrdinalIgnoreCase);
                bool matchesDictCode = string.Equals(expectedCode, _code, StringComparison.OrdinalIgnoreCase);

                if (!matchesPanelCode && !matchesDictCode)
                    return false;
            }

            if (_hasName)
            {
                string expectedName = abnormalKind == AoiAbnormalKind.PicAbnormal ? "PicAbnormal" : "AlgAbnormal";
                string expectedCode = abnormalKind == AoiAbnormalKind.PicAbnormal
                    ? dictionary.GetPicAbnormalCode(machine)
                    : dictionary.GetAlgAbnormalCode(machine);

                if (!string.Equals(expectedName, _name, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(expectedCode, _name, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            return true;
        }
    }
}
