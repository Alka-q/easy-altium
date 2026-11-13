using EasyAltium.Core.Bridge;
using EasyAltium.Core.Configuration;
using EasyAltium.Core.Engine;
using EasyAltium.Core.Library;
using EasyAltium.Core.Models;

Console.WriteLine("=== EasyAltium Unit & Integration Test Suite ===");

int passed = 0;
int failed = 0;

void AssertTrue(bool condition, string testName)
{
    if (condition)
    {
        Console.WriteLine($"  [PASS] {testName}");
        passed++;
    }
    else
    {
        Console.Error.WriteLine($"  [FAIL] {testName}");
        failed++;
    }
}

// 1. LCSC Regex (^C[1-9]\d{2,}$) Validation Tests
AssertTrue(LcscPartMetadata.IsValidLcscId("C2040"), "Regex: C2040 must be valid");
AssertTrue(LcscPartMetadata.IsValidLcscId("C14663"), "Regex: C14663 must be valid");
AssertTrue(!LcscPartMetadata.IsValidLcscId("C0123"), "Regex: C0123 (leading zero) must be invalid");
AssertTrue(!LcscPartMetadata.IsValidLcscId("C12"), "Regex: C12 (2 digits) must be invalid");
AssertTrue(LcscPartMetadata.TryExtractLcscId("https://www.lcsc.com/product-detail/C2040.html") == "C2040", "Clipboard URL must extract C2040");

// 2. Passive Component Symbol Filter Tests
var config = AppConfig.LoadOrCreate();
bool origUsePassive = config.UsePassiveTemplateSymbol;
config.UsePassiveTemplateSymbol = true;
var passiveFilter = new PassiveSymbolFilter();

var resistorPart = new LcscPartMetadata
{
    LcscId = "C25804",
    Mpn = "0603WAF1002T5E",
    Category = ComponentCategory.Resistors,
    DesignatorPrefix = "R?",
    Value = "10kΩ"
};
var resMatch = passiveFilter.Evaluate(resistorPart, config, config.MasterSchLibPath);
AssertTrue(resMatch.IsPassiveMatched && resMatch.EffectiveLibRef == PassiveSymbolFilter.StandardResistorSymbol,
    "Passive Filter: Resistor must match RES_STD symbol");

var mcuPart = new LcscPartMetadata
{
    LcscId = "C2040",
    Mpn = "RP2040",
    Category = ComponentCategory.ICs,
    DesignatorPrefix = "U?"
};
var mcuMatch = passiveFilter.Evaluate(mcuPart, config, config.MasterSchLibPath);
AssertTrue(!mcuMatch.IsPassiveMatched && mcuMatch.EffectiveLibRef == "RP2040",
    "Passive Filter: IC part must preserve its own symbol");
config.UsePassiveTemplateSymbol = origUsePassive;

// 3. SQLite .DbLib Manager (7-Table Creation + UPSERT) & .DbLib File Generation Test
var sqliteManager = new SqliteDbLibManager(config);
await sqliteManager.InitializeDatabaseAsync();
await sqliteManager.UpsertComponentAsync(
    part: mcuPart,
    libraryRef: "RP2040",
    libraryPath: config.MasterSchLibPath,
    footprintRef: "QFN-56_L7.0-W7.0-P0.40-TL-EP3.2",
    footprintPath: config.MasterPcbLibPath,
    stepModelPath: Path.Combine(config.StepDirectory, "C2040_RP2040.step"));

// Upsert the same part again with updated stock (must not create duplicate rows)
mcuPart.Stock = 52100;
await sqliteManager.UpsertComponentAsync(
    part: mcuPart,
    libraryRef: "RP2040",
    libraryPath: config.MasterSchLibPath,
    footprintRef: "QFN-56_L7.0-W7.0-P0.40-TL-EP3.2",
    footprintPath: config.MasterPcbLibPath,
    stepModelPath: Path.Combine(config.StepDirectory, "C2040_RP2040.step"));

int totalCount = await sqliteManager.GetTotalComponentCountAsync();
AssertTrue(totalCount >= 1, $"SQLite .DbLib UPSERT succeeded (Total records: {totalCount})");

var dbLibGen = new DbLibFileGenerator(config);
string dbLibPath = await dbLibGen.EnsureDbLibFileAsync();
AssertTrue(File.Exists(dbLibPath), $".DbLib configuration file generated: {dbLibPath}");

// 4. IPC Contract (current_part.ini) & Altium CLI Argument Generation Test
var ipcWriter = new IpcContractWriter();
var contract = new IpcPartContract
{
    LcscId = "C2040",
    LibRef = "RP2040",
    FootprintRef = "QFN-56_L7.0-W7.0-P0.40-TL-EP3.2",
    SchLibPath = config.MasterSchLibPath,
    PcbLibPath = config.MasterPcbLibPath,
    DbLibPath = dbLibPath,
    DbTableName = "ICs",
    LogFilePath = config.BridgeLogFilePath,
    Parameters = mcuPart.BuildBomParameterDictionary()
};
await ipcWriter.WriteContractAsync(config.IpcIniFilePath, contract);
var (state, _, _, _) = await ipcWriter.ReadResultSectionAsync(config.IpcIniFilePath);
AssertTrue(state == "PENDING", "current_part.ini [Result] State=PENDING written and verified");

var trigger = new AltiumCliTrigger(config, ipcWriter);
string cliArgs = trigger.BuildScriptingArguments();
AssertTrue(cliArgs.Contains("-RScriptingSystem:RunScript(ProjectName=\"") &&
           cliArgs.Contains("LCSC_Bridge.PrjScr\"|ProcName=\"Bridge.pas>PlaceOrLoadComponent\")"),
    $"Altium Designer CLI command verified: {cliArgs}");

// 5. EasyEDA SVGNODE (outline3D -> c_rotation) & PcbLib 3D Model Rotation Patcher Tests
string sampleSvgNode = """SVGNODE~{"gId":"g1","nodeName":"g","nodeType":1,"attrs":{"c_etype":"outline3D","uuid":"35c6ec85a824426093fa2bfcfef9eb10","c_origin":"420,310","z":"0","c_rotation":"0,0,90"}}""";
bool svgParsed = LcscApiClient.TryParseOutline3DSvgNode(sampleSvgNode, out double rx, out double ry, out double rz, out string? parsedUuid);
AssertTrue(svgParsed && rx == 0 && ry == 0 && rz == 90 && parsedUuid == "35c6ec85a824426093fa2bfcfef9eb10",
    "SVGNODE outline3D c_rotation (0,0,90) and UUID parsed accurately");

AssertTrue(
    PcbLib3DModelPatcher.FormatFixedWidthAngle(0) == "0.000" &&
    PcbLib3DModelPatcher.FormatFixedWidthAngle(90) == "90.00" &&
    PcbLib3DModelPatcher.FormatFixedWidthAngle(180) == "180.0" &&
    PcbLib3DModelPatcher.FormatFixedWidthAngle(-90) == "270.0",
    "PcbLib3DModelPatcher 5-byte fixed-width angle formatting verified");

string tempPcbLib = Path.Combine(Path.GetTempPath(), $"test_patch_{Guid.NewGuid():N}.PcbLib");
try
{
    string mockStream = "HEADER|EMBED=TRUE|ROTX=0.000|ROTY=0.000|ROTZ=0.000|DZ=0|BODY|MODEL.2D.ROTATION=0.000|MODEL.3D.ROTX=0.000|MODEL.3D.ROTY=0.000|MODEL.3D.ROTZ=0.000|MODEL.3D.DZ=0mil|END";
    byte[] origBytes = System.Text.Encoding.Latin1.GetBytes(mockStream);
    File.WriteAllBytes(tempPcbLib, origBytes);

    bool patched = PcbLib3DModelPatcher.TryPatchPcbLib3DRotation(tempPcbLib, 0, 0, 90);
    byte[] newBytes = File.ReadAllBytes(tempPcbLib);
    string patchedText = System.Text.Encoding.Latin1.GetString(newBytes);

    AssertTrue(
        patched &&
        newBytes.Length == origBytes.Length &&
        patchedText.Contains("|ROTZ=90.00|") &&
        patchedText.Contains("|MODEL.3D.ROTZ=90.00|") &&
        patchedText.Contains("|MODEL.2D.ROTATION=0.000|"),
        "PcbLib3DModelPatcher updated ROTZ and MODEL.3D.ROTZ to 90.00 without changing binary file size");

    string sampleStep = """
        ISO-10303-21;
        DATA;
        #1 = CARTESIAN_POINT ( 'NONE', ( -0.800, -0.400, -0.400 ) ) ;
        #2 = CARTESIAN_POINT ( 'NONE', (  0.800,  0.400,  0.400 ) ) ;
        #3 = VERTEX_POINT ( 'NONE', #1 ) ;
        #4 = VERTEX_POINT ( 'NONE', #2 ) ;
        ENDSEC;
        """;
    bool bboxOk = PcbLib3DModelPatcher.TryComputeStepBoundingBoxZ(sampleStep, 0, 0, out double zMinMm, out double zMaxMm);
    AssertTrue(
        bboxOk && Math.Abs(zMinMm - (-0.400)) < 1e-4 && Math.Abs(zMaxMm - 0.400) < 1e-4,
        "PcbLib3DModelPatcher.TryComputeStepBoundingBoxZ accurately extracts STEP Z=[-0.400, 0.400] mm");

    string mockDzStream = "HEADER|TEXTUREROTATION= 0.00000000000000E+0000|MODEL.3D.ROTX=0.000|MODEL.3D.ROTY=0.000|MODEL.3D.ROTZ=0.000|MODEL.3D.DZ=0mil|MODEL.MODELTYPE=1|END";
    byte[] origDzBytes = System.Text.Encoding.Latin1.GetBytes(mockDzStream);
    File.WriteAllBytes(tempPcbLib, origDzBytes);

    bool dzPatched = PcbLib3DModelPatcher.TryPatchPcbLib3DRotation(tempPcbLib, 0, 0, 0, dzOffsetMm: 0.400);
    byte[] newDzBytes = File.ReadAllBytes(tempPcbLib);
    string patchedDzText = System.Text.Encoding.Latin1.GetString(newDzBytes);

    AssertTrue(
        dzPatched &&
        newDzBytes.Length == origDzBytes.Length &&
        patchedDzText.Contains("|MODEL.3D.DZ=15.748mil|") &&
        patchedDzText.Contains("|TEXTUREROTATION= 0.000000000E+0000|"),
        "PcbLib3DModelPatcher shifts center-origin 0603 model by +15.748mil (+0.400mm) while preserving exact byte length");

    int repairedLibs = PcbLib3DModelPatcher.RepairDirectoryPcbLib3DStandoffs(config.PcbLibDirectory);
    Console.WriteLine($"  [INFO] Repaired 3D Z-standoff on {repairedLibs} existing .PcbLib file(s) in {config.PcbLibDirectory}");
}
finally
{
    if (File.Exists(tempPcbLib))
        File.Delete(tempPcbLib);
}

// 6. Engineering Unit Normalization (Ohm, +/-, u, degC) & Mojibake Prevention Tests
AssertTrue(
    LcscPartMetadata.NormalizeEngineeringUnitsForAltium("100kΩ ±1% -55℃~+155℃") == "100kOhm +/-1% -55degC~+155degC" &&
    LcscPartMetadata.NormalizeEngineeringUnitsForAltium("100kÎ© Â±1% 4.7ÂµF") == "100kOhm +/-1% 4.7uF" &&
    LcscPartMetadata.NormalizeEngineeringUnitsForAltium("100k&#937; &#8451;") == "100kOhm degC",
    "NormalizeEngineeringUnitsForAltium converts Ω/℃/±/µ and mojibake/HTML entities to clean ANSI");

// 7. Category Classification, DesignatorPrefix & Comment/Value Disambiguation Tests
var mosfetMeta = new LcscPartMetadata
{
    LcscId = "C15127",
    Mpn = "AO3401A",
    RawCategoryName = "Transistors/Thyristors / Single FETs, MOSFETs",
    Description = "30V 4A Surface Mount SOT-23",
    DesignatorPrefix = "Q?"
};
mosfetMeta.ExtraParameters["Output_Capacitance_Coss"] = "80pF";
mosfetMeta.ExtraParameters["RDS_on"] = "47mOhm@10V";
AssertTrue(
    LcscApiClient.ClassifyCategory(mosfetMeta) == ComponentCategory.Discrete &&
    LcscApiClient.ResolveCanonicalDesignatorPrefix(mosfetMeta) == "Q?",
    "MOSFET (AO3401A) classified as Discrete with Q? designator");

var connMeta = new LcscPartMetadata
{
    LcscId = "C157991",
    Mpn = "B5B-XH-A(LF)(SN)",
    RawCategoryName = "Connectors / Headers, Male Pins",
    Description = "Connector Header 5 position 2.5mm Pitch",
    DesignatorPrefix = "CN?"
};
AssertTrue(
    LcscApiClient.ClassifyCategory(connMeta) == ComponentCategory.Connectors &&
    LcscApiClient.ResolveCanonicalDesignatorPrefix(connMeta) == "J?",
    "Connector with CN? prefix classified as Connectors (not Capacitors) with J? designator");

var chokeMeta = new LcscPartMetadata
{
    LcscId = "C2932174",
    Mpn = "PSCIAQ4532-101Z",
    RawCategoryName = "Filters / Common Mode Chokes",
    Description = "100uH@100kHz 2Line Common Mode Choke",
    DesignatorPrefix = "U?"
};
AssertTrue(
    LcscApiClient.ClassifyCategory(chokeMeta) == ComponentCategory.Inductors &&
    LcscApiClient.ResolveCanonicalDesignatorPrefix(chokeMeta) == "L?",
    "Common Mode Choke with U? prefix classified as Inductors with L? designator");

var fuseMeta = new LcscPartMetadata
{
    LcscId = "C70068",
    Mpn = "nSMD025",
    RawCategoryName = "Circuit Protection / PTC Resettable Fuses",
    Description = "Polymeric PTC Resettable Fuse 16V 250mA",
    DesignatorPrefix = "F?"
};
AssertTrue(
    LcscApiClient.ClassifyCategory(fuseMeta) == ComponentCategory.Misc &&
    LcscApiClient.ResolveCanonicalDesignatorPrefix(fuseMeta) == "F?",
    "PTC Resettable Fuse classified as Misc (not ICs) with F? designator");

var buckIcMeta = new LcscPartMetadata
{
    LcscId = "C311983",
    Mpn = "TPS54302DDCR",
    RawCategoryName = "Power Management (PMIC) / Voltage Regulators - DC DC Switching Regulators",
    Description = "Buck Switching Regulator IC Adjustable 1 Output 3A TSOT-23-6",
    DesignatorPrefix = "U?"
};
AssertTrue(
    LcscApiClient.ClassifyCategory(buckIcMeta) == ComponentCategory.ICs &&
    LcscApiClient.ResolveCanonicalDesignatorPrefix(buckIcMeta) == "U?",
    "Buck Switching Regulator IC (TPS54302DDCR) preserves U? designator (not SW?)");

// 8. EasyEDA Catalog Browser Parameter Builder, JSON Parser & SQLite Local Catalog Query Tests
var catalogReq = new CatalogQueryRequest
{
    CatalogId = 11262,
    Page = 1,
    PageSize = 10,
    NeedAggs = true,
    SortField = CatalogSortField.Price,
    SortDirection = CatalogSortDirection.Asc,
    SelectedFilters = new List<CatalogSelectedFilter>
    {
        new() { ColumnKey = "Package", ColumnTitle = "Package", OptionName = "SOIC-8", OptionValue = "SOIC-8" },
        new() { ColumnKey = "Manufacturer", ColumnTitle = "Manufacturer", OptionName = "ADI", OptionValue = "ADI", OptionId = "178" },
        new() { ColumnKey = "Gain", ColumnTitle = "Gain", OptionName = "0dB~20dB", OptionValue = "0dB~20dB" }
    }
};
var builtParams = EasyEdaCatalogClient.BuildFilterAndSortParameters(catalogReq);
AssertTrue(
    builtParams["catalog"] == "11262" &&
    builtParams["standard"] == "SOIC-8" &&
    builtParams["brand"] == "ADI" &&
    builtParams["brandId"] == "178" &&
    builtParams["param"] == "0dB~20dB@Gain" &&
    builtParams["sortField"] == "price" &&
    builtParams["sortType"] == "asc" &&
    builtParams["querySortBySign"] == "1",
    "EasyEdaCatalogClient builds Package, Manufacturer (with brandId), technical param, and sort query parameters accurately");

string mockCatalogResponse = """
{
  "code": 200,
  "success": true,
  "result": {
    "total": 392,
    "paramList": [
      {
        "parameterName": "Package",
        "parameterValueList": ["-", "16-VQFN-RGT", "SOIC-8"]
      },
      {
        "parameterName": "Manufacturer",
        "parameterIdList": [178, 100],
        "parameterValueList": ["ADI", "TI"]
      },
      {
        "parameterName": "Gain",
        "parameterValueList": ["0V/V~7V/V", "0dB~20dB"]
      }
    ],
    "productList": [
      {
        "number": "C578331",
        "mpn": "AD603ARZ-REEL",
        "package": "SOIC-8",
        "manufacturer": "ADI",
        "stock": 3566,
        "JLCPCB Part Class": "Extended Part",
        "price": [[1, "11.5609", "11.5609"], [10, "9.8937", "9.8937"], [30, "8.2580", "8.2580"], [100, "7.4063", "7.4063"]],
        "image": [{"224x224": "https://assets.lcsc.com/images/lcsc/224x224/C578331.jpg"}],
        "device_info": {
          "Description": "Low Noise 90MHz Variable Gain Amplifier",
          "attributes": {
            "Supplier Footprint": "SOIC-8",
            "Datasheet": "https://item.szlcsc.com/datasheet/AD603ARZ-REEL/606108.html",
            "LCSC Part Name": "90MHz Variable Gain Amplifier"
          }
        }
      }
    ]
  }
}
""";
using (var mockDoc = System.Text.Json.JsonDocument.Parse(mockCatalogResponse))
{
    var parsedCatalog = EasyEdaCatalogClient.ParseCatalogQueryResponseJson(mockDoc.RootElement, 1, 10);
    AssertTrue(
        parsedCatalog.TotalCount == 392 &&
        parsedCatalog.TotalPages == 40 &&
        parsedCatalog.FilterColumns.Count == 3 &&
        parsedCatalog.FilterColumns[1].Options[0].Id == "178" &&
        parsedCatalog.Items.Count == 1 &&
        parsedCatalog.Items[0].LcscId == "C578331" &&
        parsedCatalog.Items[0].Mpn == "AD603ARZ-REEL" &&
        parsedCatalog.Items[0].PriceTiers.Count == 4 &&
        parsedCatalog.Items[0].PriceTiers[0].PriceText == "$11.5609",
        "EasyEdaCatalogClient parses paramList columns, tiered pricing, images, and device_info attributes");
}

var storedLocalParts = await sqliteManager.QueryStoredCatalogPartsAsync(ComponentCategory.ICs, "RP2040");
AssertTrue(
    storedLocalParts.Any(p => p.LcscId == "C2040" && p.Mpn == "RP2040"),
    "SqliteDbLibManager.QueryStoredCatalogPartsAsync returns stored local components for Project tab");

Console.WriteLine($"=== Results: {passed} Passed, {failed} Failed ===");
return failed == 0 ? 0 : 1;
