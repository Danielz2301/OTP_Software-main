using System.IO;
using System.Text;
using System.Text.Json;
using OTPSoftware.Core.Interfaces;
using OTPSoftware.Core.Models;
using OTPSoftware.Core.Services;
using Xunit;

namespace OTPSoftware.Tests;

public sealed class AoiDictionaryEncodingP2Tests : IDisposable
{
    private readonly List<string> _tempDirs = [];

    public void Dispose()
    {
        foreach (string dir in _tempDirs)
        {
            try
            {
                if (Directory.Exists(dir))
                {
                    Directory.Delete(dir, recursive: true);
                }
            }
            catch
            {
            }
        }
    }

    private (MachineConfig Machine, string GeneralCfgDir) CreateMachineDir(string name)
    {
        string machineRoot = Path.Combine(Path.GetTempPath(), "OTP_P2_T7_" + Guid.NewGuid().ToString("N"));
        string logsDir = Path.Combine(machineRoot, "logs");
        string generalCfgDir = Path.Combine(machineRoot, "GeneralCfg");
        Directory.CreateDirectory(logsDir);
        Directory.CreateDirectory(generalCfgDir);
        _tempDirs.Add(machineRoot);

        string logPath = Path.Combine(logsDir, "OTP_1.log");
        File.WriteAllText(logPath, string.Empty, Encoding.UTF8);

        var machine = new MachineConfig
        {
            Name = name,
            Enabled = true,
            LogPath = logPath
        };
        return (machine, generalCfgDir);
    }

    [Fact]
    public async Task LoadMachineSnapshot_CorruptOrLockedDefectType_StillLoadsValidDefectGradeSetting()
    {
        var (machine, generalCfgDir) = CreateMachineDir("M_BAD_DT");
        string defectTypePath = Path.Combine(generalCfgDir, "DefectType.json");
        string defectGradePath = Path.Combine(generalCfgDir, "defectGradeSetting.json");

        File.WriteAllText(defectTypePath, "{ corrupt-json", new UTF8Encoding(false));
        File.WriteAllText(
            defectGradePath,
            """
            {
              "PicAbnormal": { "code": "PIC_GRADE_ONLY" },
              "AlgAbnormal": { "code": "ALG_GRADE_ONLY" },
              "Defect": [
                { "Code": "MCUST1", "IndexCode": 2, "Name": "自定义亮点" }
              ]
            }
            """,
            new UTF8Encoding(false));

        var fakeCamera = new TrackingCameraImageService();
        var service = new AoiDefectDictionaryService(cameraImageService: fakeCamera);

        await service.EnsureLoadedForMachinesAsync([machine]);

        Assert.Equal("PIC_GRADE_ONLY", service.GetPicAbnormalCode("M_BAD_DT"));
        Assert.Equal("ALG_GRADE_ONLY", service.GetAlgAbnormalCode("M_BAD_DT"));
        AoiDefectMetadata customGradeMeta = service.Classify("M_BAD_DT", new AoiDefectPoint { DefectCode = "MCUST1" });
        Assert.Equal("BrightDot", customGradeMeta.MesBelong);
        Assert.Equal("自定义亮点", customGradeMeta.Name);
        Assert.Equal("Module", customGradeMeta.Origin);
        AoiDefectMetadata fallbackTypeMeta = service.Classify("M_BAD_DT", new AoiDefectPoint { DefectTypeId = 10 });
        Assert.Equal("MuraDark", fallbackTypeMeta.Code);
        Assert.Equal(0, fakeCamera.MarkHostUnreachableCount);

        // Case 2: DefectType.json locked exclusively (FileShare.None) while defectGradeSetting.json is updated.
        File.WriteAllText(
            defectTypePath,
            """
            {
              "DefectType": [
                { "Type": 10, "Code": "LockedCustomType", "MESbelong": "Mura", "belong": 3, "Name": "锁定类型" }
              ]
            }
            """,
            new UTF8Encoding(false));
        File.WriteAllText(
            defectGradePath,
            """
            {
              "PicAbnormal": { "code": "PIC_LOCKED_DT" },
              "AlgAbnormal": { "code": "MFPTN" },
              "Defect": [
                { "Code": "MCUST2", "IndexCode": 2, "Name": "锁定后仍加载" }
              ]
            }
            """,
            new UTF8Encoding(false));

        using (var exclusiveLock = new FileStream(defectTypePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            await service.EnsureLoadedForMachinesAsync([machine]);
        }

        Assert.Equal("PIC_LOCKED_DT", service.GetPicAbnormalCode("M_BAD_DT"));
        AoiDefectMetadata gradeAfterLock = service.Classify("M_BAD_DT", new AoiDefectPoint { DefectCode = "MCUST2" });
        Assert.Equal("锁定后仍加载", gradeAfterLock.Name);
        Assert.Equal("MuraDark", service.Classify("M_BAD_DT", new AoiDefectPoint { DefectTypeId = 10 }).Code);
        Assert.Equal(0, fakeCamera.MarkHostUnreachableCount);
    }

    [Fact]
    public async Task LoadMachineSnapshot_CorruptDefectGradeSetting_StillLoadsValidDefectType()
    {
        var (machine, generalCfgDir) = CreateMachineDir("M_BAD_GRADE");
        string defectTypePath = Path.Combine(generalCfgDir, "DefectType.json");
        string defectGradePath = Path.Combine(generalCfgDir, "defectGradeSetting.json");

        File.WriteAllText(
            defectTypePath,
            """
            {
              "DefectType": [
                { "Type": 250, "Code": "CustomDefect250", "MESbelong": "Line", "belong": 2, "Name": "定制线缺陷" }
              ]
            }
            """,
            new UTF8Encoding(false));
        File.WriteAllText(defectGradePath, "{ corrupt-grade-json", new UTF8Encoding(false));

        var fakeCamera = new TrackingCameraImageService();
        var service = new AoiDefectDictionaryService(cameraImageService: fakeCamera);

        await service.EnsureLoadedForMachinesAsync([machine]);

        AoiDefectMetadata meta250 = service.Classify("M_BAD_GRADE", new AoiDefectPoint { DefectTypeId = 250 });
        Assert.Equal("CustomDefect250", meta250.Code);
        Assert.Equal("Line", meta250.MesBelong);
        Assert.Equal("定制线缺陷", meta250.Name);
        Assert.Equal("DefectType", meta250.Origin);
        Assert.Equal(AoiDefectDictionaryService.DefaultPicAbnormalCode, service.GetPicAbnormalCode("M_BAD_GRADE"));
        Assert.Equal(0, fakeCamera.MarkHostUnreachableCount);

        // Case 2: defectGradeSetting.json exceeds MaxConfigFileBytes (4 MB).
        File.WriteAllText(
            defectTypePath,
            """
            {
              "DefectType": [
                { "Type": 251, "Code": "CustomDefect251", "MESbelong": "BrightDot", "belong": 1, "Name": "定制亮点251" }
              ]
            }
            """,
            new UTF8Encoding(false));
        byte[] oversizedBytes = new byte[AoiDefectDictionaryService.MaxConfigFileBytes + 1];
        Array.Fill(oversizedBytes, (byte)' ');
        byte[] prefix = Encoding.UTF8.GetBytes("""{"PicAbnormal":{"code":"PIC_TOO_BIG"}}""");
        Buffer.BlockCopy(prefix, 0, oversizedBytes, 0, prefix.Length);
        File.WriteAllBytes(defectGradePath, oversizedBytes);

        await service.EnsureLoadedForMachinesAsync([machine]);

        AoiDefectMetadata meta251 = service.Classify("M_BAD_GRADE", new AoiDefectPoint { DefectTypeId = 251 });
        Assert.Equal("CustomDefect251", meta251.Code);
        Assert.Equal("BrightDot", meta251.MesBelong);
        Assert.Equal(AoiDefectDictionaryService.DefaultPicAbnormalCode, service.GetPicAbnormalCode("M_BAD_GRADE"));
        Assert.Equal(0, fakeCamera.MarkHostUnreachableCount);
    }

    [Fact]
    public async Task LoadMachineSnapshot_WhenBothFilesFailWithError_ReturnsVerifiedAbsentFalseAndPreservesPreviousSnapshot()
    {
        var (machine, generalCfgDir) = CreateMachineDir("M_PRESERVE");
        string defectTypePath = Path.Combine(generalCfgDir, "DefectType.json");
        string defectGradePath = Path.Combine(generalCfgDir, "defectGradeSetting.json");

        File.WriteAllText(
            defectTypePath,
            """
            {
              "DefectType": [
                { "Type": 260, "Code": "Custom260", "MESbelong": "Mura", "belong": 3, "Name": "保留Mura" }
              ]
            }
            """,
            new UTF8Encoding(false));
        File.WriteAllText(
            defectGradePath,
            """
            {
              "PicAbnormal": { "code": "PIC_PRESERVED" },
              "AlgAbnormal": { "code": "ALG_PRESERVED" },
              "Defect": [
                { "Code": "MKEEP", "IndexCode": 260, "Name": "保留Code" }
              ]
            }
            """,
            new UTF8Encoding(false));

        var service = new AoiDefectDictionaryService(cameraImageService: new TrackingCameraImageService());
        await service.EnsureLoadedForMachinesAsync([machine]);

        Assert.Equal("PIC_PRESERVED", service.GetPicAbnormalCode("M_PRESERVE"));
        Assert.Equal("PIC_PRESERVED", service.PicAbnormalCode);
        Assert.Equal("Custom260", service.Classify("M_PRESERVE", new AoiDefectPoint { DefectTypeId = 260 }).Code);

        // 1. Corrupt both files -> previous snapshot must NOT be deleted.
        File.WriteAllText(defectTypePath, "{ bad-json", new UTF8Encoding(false));
        File.WriteAllText(defectGradePath, "{ bad-json", new UTF8Encoding(false));
        await service.EnsureLoadedForMachinesAsync([machine]);

        Assert.Equal("PIC_PRESERVED", service.GetPicAbnormalCode("M_PRESERVE"));
        Assert.Equal("PIC_PRESERVED", service.PicAbnormalCode);
        Assert.Equal("Custom260", service.Classify("M_PRESERVE", new AoiDefectPoint { DefectTypeId = 260 }).Code);

        // 2. Lock both files -> previous snapshot must NOT be deleted.
        using (var lockDt = new FileStream(defectTypePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        using (var lockGrade = new FileStream(defectGradePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            await service.EnsureLoadedForMachinesAsync([machine]);
        }

        Assert.Equal("PIC_PRESERVED", service.GetPicAbnormalCode("M_PRESERVE"));
        Assert.Equal("PIC_PRESERVED", service.PicAbnormalCode);

        // 3. One missing + one 0-byte empty (or wrong root schema) -> previous snapshot must NOT be deleted.
        File.Delete(defectGradePath);
        File.WriteAllBytes(defectTypePath, []);
        await service.EnsureLoadedForMachinesAsync([machine]);

        Assert.Equal("PIC_PRESERVED", service.GetPicAbnormalCode("M_PRESERVE"));
        Assert.Equal("PIC_PRESERVED", service.PicAbnormalCode);

        File.WriteAllText(defectTypePath, """{ "UnexpectedRoot": [] }""", new UTF8Encoding(false));
        await service.EnsureLoadedForMachinesAsync([machine]);

        Assert.Equal("PIC_PRESERVED", service.GetPicAbnormalCode("M_PRESERVE"));
        Assert.Equal("PIC_PRESERVED", service.PicAbnormalCode);

        // 4. Both files genuinely deleted while machine root still exists -> VerifiedAbsent == true prunes previous snapshot.
        File.Delete(defectTypePath);
        await service.EnsureLoadedForMachinesAsync([machine]);

        Assert.Equal(AoiDefectDictionaryService.DefaultPicAbnormalCode, service.GetPicAbnormalCode("M_PRESERVE"));
        Assert.Equal(AoiDefectDictionaryService.DefaultPicAbnormalCode, service.PicAbnormalCode);
        Assert.Equal("Fallback", service.Classify("M_PRESERVE", new AoiDefectPoint { DefectTypeId = 260 }).Origin);
    }

    [Fact]
    public async Task LoadMachineSnapshot_SupportsTrailingCommasCommentsUtf8BomUtf16AndGb18030()
    {
        var service = new AoiDefectDictionaryService(cameraImageService: new TrackingCameraImageService());

        // 1. Comments + trailing commas (UTF-8 no BOM)
        var (machineLenient, dirLenient) = CreateMachineDir("M_LENIENT");
        File.WriteAllText(
            Path.Combine(dirLenient, "DefectType.json"),
            """
            // leading comment
            {
              /* block comment */
              "DefectType": [
                { "Type": 301, "Code": "LenientCode", "MESbelong": "BrightDot", "belong": 1, "Name": "注释尾逗号", },
              ],
            }
            """,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.WriteAllText(
            Path.Combine(dirLenient, "defectGradeSetting.json"),
            """
            {
              // inline comment
              "PicAbnormal": { "code": "PIC_LENIENT", }, /* trailing */
            }
            """,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        // 2. UTF-8 WITH BOM (EF BB BF) + Chinese names + trailing commas
        var (machineUtf8Bom, dirUtf8Bom) = CreateMachineDir("M_UTF8_BOM");
        File.WriteAllText(
            Path.Combine(dirUtf8Bom, "DefectType.json"),
            """
            {
              "DefectType": [
                { "Type": 302, "Code": "Utf8BomDot", "MESbelong": "BlackDot", "belong": 1, "Name": "亮点黑点UTF8BOM", },
              ]
            }
            """,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        // 3. UTF-16 LE BOM (FF FE) and UTF-16 BE BOM (FE FF)
        var (machineUtf16, dirUtf16) = CreateMachineDir("M_UTF16");
        File.WriteAllText(
            Path.Combine(dirUtf16, "DefectType.json"),
            """
            {
              "DefectType": [
                { "Type": 303, "Code": "Utf16LeCode", "MESbelong": "Mura", "belong": 3, "Name": "UTF16LE亮点" }
              ]
            }
            """,
            Encoding.Unicode);
        File.WriteAllText(
            Path.Combine(dirUtf16, "defectGradeSetting.json"),
            """
            {
              "PicAbnormal": { "code": "PIC_UTF16BE" },
              "Defect": [
                { "Code": "G_UTF16BE", "IndexCode": 303, "Name": "UTF16BE黑点" }
              ]
            }
            """,
            Encoding.BigEndianUnicode);

        // 4. GB18030 (CP54936) without BOM
        Encoding gb18030 = CodePagesEncodingProvider.Instance.GetEncoding(54936)!;
        var (machineGb, dirGb) = CreateMachineDir("M_GB18030");
        string gbDefectTypeJson = """
            {
              "DefectType": [
                { "Type": 304, "Code": "GbBright", "MESbelong": "BrightDot", "belong": 1, "Name": "亮点" },
                { "Type": 305, "Code": "GbDark", "MESbelong": "BlackDot", "belong": 1, "Name": "黑点" }
              ]
            }
            """;
        string gbGradeJson = """
            {
              "PicAbnormal": { "code": "PIC_GB18030" },
              "Defect": [
                { "Code": "GB_CODE", "IndexCode": 304, "Name": "亮点等级" }
              ]
            }
            """;
        File.WriteAllBytes(Path.Combine(dirGb, "DefectType.json"), gb18030.GetBytes(gbDefectTypeJson));
        File.WriteAllBytes(Path.Combine(dirGb, "defectGradeSetting.json"), gb18030.GetBytes(gbGradeJson));

        await service.EnsureLoadedForMachinesAsync([machineLenient, machineUtf8Bom, machineUtf16, machineGb]);

        Assert.Equal("PIC_LENIENT", service.GetPicAbnormalCode("M_LENIENT"));
        Assert.Equal("注释尾逗号", service.Classify("M_LENIENT", new AoiDefectPoint { DefectTypeId = 301 }).Name);

        Assert.Equal("亮点黑点UTF8BOM", service.Classify("M_UTF8_BOM", new AoiDefectPoint { DefectTypeId = 302 }).Name);

        Assert.Equal("PIC_UTF16BE", service.GetPicAbnormalCode("M_UTF16"));
        Assert.Equal("UTF16LE亮点", service.Classify("M_UTF16", new AoiDefectPoint { DefectTypeId = 303 }).Name);
        Assert.Equal("UTF16BE黑点", service.Classify("M_UTF16", new AoiDefectPoint { DefectCode = "G_UTF16BE" }).Name);

        Assert.Equal("PIC_GB18030", service.GetPicAbnormalCode("M_GB18030"));
        Assert.Equal("亮点", service.Classify("M_GB18030", new AoiDefectPoint { DefectTypeId = 304 }).Name);
        Assert.Equal("黑点", service.Classify("M_GB18030", new AoiDefectPoint { DefectTypeId = 305 }).Name);
        Assert.Equal("亮点等级", service.Classify("M_GB18030", new AoiDefectPoint { DefectCode = "GB_CODE" }).Name);
    }

    [Fact]
    public async Task LoadMachineSnapshot_EnforcesMaxConfigFileBytesDuringStreamRead()
    {
        var (machine, generalCfgDir) = CreateMachineDir("M_MAXBYTES");
        string defectTypePath = Path.Combine(generalCfgDir, "DefectType.json");
        string defectGradePath = Path.Combine(generalCfgDir, "defectGradeSetting.json");

        // 1. Exact MaxConfigFileBytes (4 MB) valid JSON must succeed.
        byte[] exactMaxBytes = new byte[AoiDefectDictionaryService.MaxConfigFileBytes];
        Array.Fill(exactMaxBytes, (byte)' ');
        byte[] validPayload = Encoding.UTF8.GetBytes("""{"DefectType":[{"Type":401,"Code":"Exact4MB","MESbelong":"BrightDot","belong":1,"Name":"Exact4MB"}]}""");
        Buffer.BlockCopy(validPayload, 0, exactMaxBytes, 0, validPayload.Length);
        File.WriteAllBytes(defectTypePath, exactMaxBytes);

        File.WriteAllText(
            defectGradePath,
            """{"PicAbnormal":{"code":"PIC_EXACT_4MB"}}""",
            new UTF8Encoding(false));

        var fakeCamera = new TrackingCameraImageService();
        var service = new AoiDefectDictionaryService(cameraImageService: fakeCamera);
        await service.EnsureLoadedForMachinesAsync([machine]);

        Assert.Equal("Exact4MB", service.Classify("M_MAXBYTES", new AoiDefectPoint { DefectTypeId = 401 }).Code);
        Assert.Equal("PIC_EXACT_4MB", service.GetPicAbnormalCode("M_MAXBYTES"));

        // 2. MaxConfigFileBytes + 1 in DefectType.json is rejected cleanly while valid defectGradeSetting.json still loads.
        byte[] overMaxBytes = new byte[AoiDefectDictionaryService.MaxConfigFileBytes + 1];
        Array.Fill(overMaxBytes, (byte)' ');
        byte[] overPayload = Encoding.UTF8.GetBytes("""{"DefectType":[{"Type":402,"Code":"Over4MB","MESbelong":"BrightDot","belong":1,"Name":"Over4MB"}]}""");
        Buffer.BlockCopy(overPayload, 0, overMaxBytes, 0, overPayload.Length);
        File.WriteAllBytes(defectTypePath, overMaxBytes);
        File.WriteAllText(
            defectGradePath,
            """{"PicAbnormal":{"code":"PIC_UNDER_4MB"}}""",
            new UTF8Encoding(false));

        await service.EnsureLoadedForMachinesAsync([machine]);

        Assert.Equal("PIC_UNDER_4MB", service.GetPicAbnormalCode("M_MAXBYTES"));
        Assert.Equal("Fallback", service.Classify("M_MAXBYTES", new AoiDefectPoint { DefectTypeId = 402 }).Origin);
        Assert.Equal(0, fakeCamera.MarkHostUnreachableCount);

        // 3. When BOTH files exceed MaxConfigFileBytes, previous valid snapshot is preserved (VerifiedAbsent == false).
        File.WriteAllBytes(defectGradePath, overMaxBytes);
        await service.EnsureLoadedForMachinesAsync([machine]);

        Assert.Equal("PIC_UNDER_4MB", service.GetPicAbnormalCode("M_MAXBYTES"));

        // 4. Non-seekable stream (simulating mid-read file growth) enforces MaxConfigFileBytes + 1 cap.
        using (var exactNonSeekable = new NonSeekableMemoryStream(exactMaxBytes))
        {
            Assert.True(AoiDefectDictionaryService.TryReadBoundedBytes(
                exactNonSeekable,
                AoiDefectDictionaryService.MaxConfigFileBytes,
                CancellationToken.None,
                out byte[] readBytes));
            Assert.Equal(AoiDefectDictionaryService.MaxConfigFileBytes, readBytes.Length);
        }

        using (var overNonSeekable = new NonSeekableMemoryStream(overMaxBytes))
        {
            Assert.False(AoiDefectDictionaryService.TryReadBoundedBytes(
                overNonSeekable,
                AoiDefectDictionaryService.MaxConfigFileBytes,
                CancellationToken.None,
                out _));
        }
    }

    [Fact]
    public async Task LoadMachineSnapshot_CancellationIsNotSwallowedByPerFileIsolation()
    {
        var (machine, generalCfgDir) = CreateMachineDir("M_CANCEL");
        File.WriteAllText(
            Path.Combine(generalCfgDir, "DefectType.json"),
            """{"DefectType":[{"Type":501,"Code":"Cancel501","MESbelong":"Mura","belong":3,"Name":"Cancel"}]}""",
            new UTF8Encoding(false));

        using var cts = new CancellationTokenSource();
        var service = new AoiDefectDictionaryService(cameraImageService: new TrackingCameraImageService())
        {
            BeforeGeneralCfgFileLoadForTest = _ => cts.Cancel()
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.EnsureLoadedForMachinesAsync([machine], cts.Token));
    }

    [Fact]
    public void ParseJsonBytesWithEncodingFallback_HandlesAllEncodingsAndRejectsUtf32LeAndEmpty()
    {
        // UTF-8 BOM (EF BB BF) + comments + trailing commas + Chinese
        Encoding utf8Bom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
        byte[] utf8BomJson = [.. utf8Bom.GetPreamble(), .. utf8Bom.GetBytes("""/* c */ { "Name": "亮点", }""")];
        Assert.Equal([0xEF, 0xBB, 0xBF], utf8BomJson[..3]);
        using (JsonDocument doc = AoiDefectDictionaryService.ParseJsonBytesWithEncodingFallback(utf8BomJson))
        {
            Assert.Equal("亮点", doc.RootElement.GetProperty("Name").GetString());
        }

        // UTF-16 LE BOM (FF FE)
        byte[] utf16LeJson = [.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes("""{ "Name": "黑点LE", }""")];
        Assert.Equal([0xFF, 0xFE], utf16LeJson[..2]);
        using (JsonDocument doc = AoiDefectDictionaryService.ParseJsonBytesWithEncodingFallback(utf16LeJson))
        {
            Assert.Equal("黑点LE", doc.RootElement.GetProperty("Name").GetString());
        }

        // UTF-16 BE BOM (FE FF)
        byte[] utf16BeJson = [.. Encoding.BigEndianUnicode.GetPreamble(), .. Encoding.BigEndianUnicode.GetBytes("""{ "Name": "黑点BE", }""")];
        Assert.Equal([0xFE, 0xFF], utf16BeJson[..2]);
        using (JsonDocument doc = AoiDefectDictionaryService.ParseJsonBytesWithEncodingFallback(utf16BeJson))
        {
            Assert.Equal("黑点BE", doc.RootElement.GetProperty("Name").GetString());
        }

        // GB18030 without BOM
        Encoding gb18030 = CodePagesEncodingProvider.Instance.GetEncoding(54936)!;
        byte[] gbJson = gb18030.GetBytes("""{ "Name": "亮点黑点", }""");
        using (JsonDocument doc = AoiDefectDictionaryService.ParseJsonBytesWithEncodingFallback(gbJson))
        {
            Assert.Equal("亮点黑点", doc.RootElement.GetProperty("Name").GetString());
        }

        // UTF-32 LE BOM (FF FE 00 00) must NOT be misdecoded as UTF-16 LE with NUL characters.
        byte[] utf32LeBomJson = Encoding.UTF32.GetPreamble()
            .Concat(Encoding.UTF32.GetBytes("""{"Name":"ok"}"""))
            .ToArray();
        Assert.ThrowsAny<JsonException>(() =>
            AoiDefectDictionaryService.ParseJsonBytesWithEncodingFallback(utf32LeBomJson));

        // Empty, whitespace-only, comments-only, and BOM-only payloads must throw JsonException.
        byte[][] invalidPayloads =
        [
            [],
            Encoding.UTF8.GetBytes("   \r\n\t "),
            Encoding.UTF8.GetBytes("// only comment\n/* block */"),
            [0xEF, 0xBB, 0xBF],
            [0xFF, 0xFE],
            [0xFE, 0xFF],
            [0xFF, 0xFE, 0x00, 0x00],
            // UTF-8 BOM followed by invalid UTF-8 inside a JSON string (C1 C1)
            [0xEF, 0xBB, 0xBF, (byte)'{', (byte)'"', (byte)'N', (byte)'"', (byte)':', (byte)'"', 0xC1, 0xC1, (byte)'"', (byte)'}'],
            // Odd-byte truncated UTF-16 LE / BE
            [0xFF, 0xFE, (byte)'{', 0x00, (byte)'}'],
            [0xFE, 0xFF, 0x00, (byte)'{', 0x00]
        ];

        foreach (byte[] payload in invalidPayloads)
        {
            Assert.ThrowsAny<JsonException>(() =>
                AoiDefectDictionaryService.ParseJsonBytesWithEncodingFallback(payload));
        }
    }

    private sealed class NonSeekableMemoryStream(byte[] data) : MemoryStream(data, writable: false)
    {
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
    }

    private sealed class TrackingCameraImageService : ICameraImageService
    {
        private int _markHostUnreachableCount;

        public int MarkHostUnreachableCount => Volatile.Read(ref _markHostUnreachableCount);

        public Task<bool> TestHostReachableAsync(string? uncPath, int timeoutMs = 1200, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);

        public bool IsHostCircuitOpen(string? path) => false;

        public void MarkHostUnreachable(string? path) => Interlocked.Increment(ref _markHostUnreachableCount);

        public Task<string?> FindPanelImageFolderAsync(
            string rootPath,
            string panelName,
            string sideCode,
            DateTime? timestamp,
            bool skipHostCheck = false,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(null);

        public IReadOnlyList<CameraEndpointDescriptor> GetCameraEndpoints(OtpSettings settings) => [];

        public Task<IReadOnlyList<CameraHealthStatus>> CheckCameraEndpointsHealthAsync(
            IReadOnlyList<CameraEndpointDescriptor> endpoints,
            int timeoutMs = 600,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<CameraHealthStatus>>([]);
    }
}
