using System.Security.Cryptography;

namespace GurobiTimetablingResearch.ReadOnlyValidation.Input;

public sealed record InputFileAudit(
    string FileName,
    string CanonicalPath,
    IReadOnlyList<string> Headers,
    int DataRowCount,
    long Bytes,
    string Sha256);

public sealed record InputSchemaFinding(
    string Severity,
    string Code,
    string FileName,
    int? SourceLine,
    string? Field,
    string Message);

public sealed record InputSchemaAuditResult(
    IReadOnlyList<InputFileAudit> Files,
    IReadOnlyList<InputSchemaFinding> Findings)
{
    public bool HasErrors => Findings.Any(finding => finding.Severity == "ERROR");
    public bool HasUnsupported => Findings.Any(finding => finding.Severity == "UNSUPPORTED");
}

public static class InputSchemaAuditor
{
    private static readonly IReadOnlyDictionary<string, string[]> Schemas =
        new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["!计算目标区段.csv"] = ["区间顺序", "区间名称"],
            ["车站.csv"] = ["车站名称"],
            ["车站时段停站次数.csv"] = ["车站名称", "列车种类", "时段起点", "时段终点", "最小停站次数", "最大停站次数"],
            ["股道.csv"] = ["车站名称", "股道名称"],
            ["间隔时间.csv"] = ["前车进路序号", "后车进路序号", "最小间隔时间"],
            ["进路.csv"] = ["进路序号", "车站名称", "区间名称", "股道名称", "作业类型"],
            ["列车.csv"] = ["列车序号", "车次", "列车种类", "站顺", "车站名称", "区间名称", "到点", "发点", "出发左偏权重", "出发右偏权重", "理想停站", "停站偏差权重", "停站要求", "最小停站时间", "最大停站时间", "运行标尺", "慢行标尺", "最小慢行调整", "最大慢行调整", "最早到达时刻", "最晚到达时刻", "最早出发时刻", "最晚出发时刻"],
            ["列车区段旅行时间要求.csv"] = ["列车序号", "区段始站", "区段终站", "最大旅行时间"],
            ["列车区段停站次数.csv"] = ["列车序号", "区段始站", "区段终站", "最小停站次数", "最大停站次数", "是否统计始站", "是否统计终站"],
            ["列车特殊作业股道限制.csv"] = ["列车序号", "站顺", "车站名称", "限制股道"],
            ["列车停站股道.csv"] = ["列车序号", "站顺", "车站名称", "股道集合"],
            ["列车通过股道.csv"] = ["列车序号", "站顺", "车站名称", "股道集合"],
            ["慢行标尺.csv"] = ["标尺名称", "区间名称", "慢行时分（上行）", "慢行时分（下行）"],
            ["区间.csv"] = ["区间名称", "区间前站", "区间后站", "区间行别", "区间性质", "区间长度"],
            ["天窗.csv"] = ["区间名称", "区间前站", "是否包含前站", "区间后站", "是否包含后站", "天窗行别", "开始时间", "结束时间"],
            ["无待避停站时间.csv"] = ["列车序号", "站顺", "车站名称", "最小停站时间", "最大停站时间"],
            ["运行标尺.csv"] = ["标尺名称", "区间名称", "运行时分（上行）", "起车附加（上行）", "停车附加（上行）", "运行时分（下行）", "起车附加（下行）", "停车附加（下行）"]
        };

    public static InputSchemaAuditResult Audit(string dataDirectory)
    {
        string canonicalDirectory = Path.GetFullPath(dataDirectory);
        List<InputFileAudit> files = [];
        List<InputSchemaFinding> findings = [];
        if (!Directory.Exists(canonicalDirectory))
        {
            findings.Add(new InputSchemaFinding("ERROR", "DATA_DIRECTORY_MISSING", string.Empty, null, null,
                $"Data directory does not exist: {canonicalDirectory}"));
            return new InputSchemaAuditResult(files, findings);
        }

        string[] actualCsvs = Directory.GetFiles(canonicalDirectory, "*.csv", SearchOption.TopDirectoryOnly);
        foreach (string actual in actualCsvs.OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
        {
            string fileName = Path.GetFileName(actual);
            string[] lines = File.ReadAllLines(actual);
            string[] headers = lines.Length == 0 ? [] : ParseCsvLine(lines[0]).ToArray();
            int rows = lines.Skip(1).Count(line => !string.IsNullOrWhiteSpace(line));
            files.Add(new InputFileAudit(
                fileName,
                Path.GetFullPath(actual),
                headers,
                rows,
                new FileInfo(actual).Length,
                ComputeSha256(actual)));

            if (!Schemas.TryGetValue(fileName, out string[]? expected))
            {
                findings.Add(new InputSchemaFinding("UNSUPPORTED", "UNSUPPORTED_FILE", fileName, 1, null,
                    $"CSV file is not part of the frozen 17-file schema: {fileName}"));
                continue;
            }
            if (lines.Length == 0)
            {
                findings.Add(new InputSchemaFinding("ERROR", "EMPTY_FILE", fileName, 1, null,
                    $"Required CSV is empty: {fileName}"));
                continue;
            }

            foreach (string required in expected.Where(required => !headers.Contains(required, StringComparer.Ordinal)))
            {
                findings.Add(new InputSchemaFinding("ERROR", "MISSING_COLUMN", fileName, 1, required,
                    $"Required column '{required}' is missing from {fileName}."));
            }
            foreach (string unexpected in headers.Where(header => !expected.Contains(header, StringComparer.Ordinal)))
            {
                findings.Add(new InputSchemaFinding("UNSUPPORTED", "UNSUPPORTED_COLUMN", fileName, 1, unexpected,
                    $"Column '{unexpected}' is outside the frozen schema for {fileName}."));
            }
        }

        foreach (string requiredFile in Schemas.Keys.Where(required =>
                     !actualCsvs.Any(actual => string.Equals(Path.GetFileName(actual), required, StringComparison.OrdinalIgnoreCase))))
        {
            findings.Add(new InputSchemaFinding("ERROR", "MISSING_FILE", requiredFile, null, null,
                $"Required CSV is missing: {requiredFile}"));
        }

        return new InputSchemaAuditResult(files, findings);
    }

    private static IEnumerable<string> ParseCsvLine(string line)
    {
        List<string> values = [];
        bool quoted = false;
        System.Text.StringBuilder current = new();
        for (int index = 0; index < line.Length; index++)
        {
            char character = line[index];
            if (character == '"')
            {
                if (quoted && index + 1 < line.Length && line[index + 1] == '"')
                {
                    current.Append('"');
                    index++;
                }
                else
                {
                    quoted = !quoted;
                }
            }
            else if (character == ',' && !quoted)
            {
                values.Add(current.ToString().Trim().TrimStart('\uFEFF'));
                current.Clear();
            }
            else
            {
                current.Append(character);
            }
        }
        values.Add(current.ToString().Trim().TrimStart('\uFEFF'));
        return values;
    }

    private static string ComputeSha256(string path)
    {
        using FileStream stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}
