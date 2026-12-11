using System.Text;
using HistoryStrenua.SolidWorks;

namespace HistoryStrenua;

/// <summary>
/// Compago 标准件与参数化装配体插入（2.1.0）：经命令总线调用 <c>compago.*</c> 生成 STEP，
/// 转存为 SolidWorks 文件放进总装旁「标准件」，按零件原点与三轴朝向插进当前总装。
/// </summary>
internal static class CompagoInsert
{
    public static QuickCommand Command { get; } = new(
        Key: "compago-insert",
        CommandName: StrenuaIdentity.Domain + ".compago.insert",
        Title: "插入Compago件",
        CatalogSummary: "调用 Compago 生成标准件 STEP 并插入当前总装",
        Summary: "经总线调用 compago.* 生成标准件/装配体 STEP，远端生成时自动下载，另存为 SW 文件放进总装旁「标准件」，按零件原点插进当前总装。",
        Usage: "「指令」写要调用的 compago 生成指令，如 compago.transmission.gear type=spur module_mm=2 teeth=24 width_mm=20（可省略 compago. 前缀；参数值含空格或分号时请加引号）。"
               + "「位置」x,y,z（总装 mm，省略为 0,0,0；几个分号隔开），「朝向」如 X,-Z,Y；或用「矩阵」代替；「文件名」指定保存进「标准件」的名字（不写扩展名）；insert=否 只转存不插；refresh=是 忽略缓存重新生成。",
        Run: QuickCommand.Unbound,
        Parameters:
        [
            new QuickParameter("command", "指令", "Compago 生成指令文本（如 compago.transmission.gear type=spur module_mm=2 teeth=24）", true),
            new QuickParameter("at", "位置", "x,y,z（总装 mm），分号隔开插几个；省略为 0,0,0；给了矩阵就不写", false, 1),
            new QuickParameter("axes", "朝向", "零件 x,y,z 轴朝向，如 X,-Z,Y；省略不转", false, 1),
            new QuickParameter("fix", "固定", "是（默认）/ 否", false, 1),
            new QuickParameter("matrix", "矩阵", "12 或 16 个数的变换，分号隔开插几个；代替位置和朝向", false, 2),
            new QuickParameter("name", "文件名", "保存到「标准件」的 SW 文件名（不含扩展名）；省略时自动按型号与参数命名", false, 2),
            new QuickParameter("insert", "插入", "否 = 只生成并转存进标准件、不插进总装；省略为是", false, 3),
            new QuickParameter("refresh", "重转", "是 = 忽略已有缓存，重新调用 Compago 生成并覆盖本地 SW 文件", false, 3),
        ],
        Example: StrenuaIdentity.Domain + ".compago.insert command=\"compago.transmission.gear type=spur module_mm=2 teeth=24 width_mm=20\"",
        Bind: arguments =>
        {
            var command = CompagoRules.NormalizeCommand(QuickArgs.Name(arguments, "command"));
            var name = QuickArgs.Optional(arguments, "name");
            var fix = QuickArgs.Optional(arguments, "fix") is null || QuickArgs.Flag(arguments, "fix");
            var insert = QuickArgs.Optional(arguments, "insert") is null || QuickArgs.Flag(arguments, "insert");
            var refresh = QuickArgs.Flag(arguments, "refresh");

            IReadOnlyList<(double[,] Axes, (double X, double Y, double Z) Origin)> points;
            if (QuickArgs.Optional(arguments, "matrix") is { } matrix)
            {
                if (QuickArgs.Optional(arguments, "at") is not null || QuickArgs.Optional(arguments, "axes") is not null)
                    throw new QuickArgumentException("给了 matrix= 就不要再写 at= / axes=。");
                points = Split(matrix).Select(ModelSpec.Matrix).ToList();
            }
            else
            {
                var axes = ModelSpec.Axes(QuickArgs.Optional(arguments, "axes") ?? "X,Y,Z");
                var at = QuickArgs.Optional(arguments, "at");
                points = at is null
                    ? [(axes, (0, 0, 0))]
                    : Split(at).Select(text => (axes, ModelSpec.Point(text, "at"))).ToList();
            }

            return context => Execute(context, command, name, points, fix, insert, refresh);
        },
        SelfReport: true);

    private static IEnumerable<string> Split(string text)
        => text.Split([';', '；'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static QuickOutcome Execute(
        QuickCommandContext context,
        string command,
        string? customName,
        IReadOnlyList<(double[,] Axes, (double X, double Y, double Z) Origin)> points,
        bool fix,
        bool insert,
        bool refresh)
    {
        var api = context.Api;
        var application = context.Session.Application;
        var (assembly, dir, assemblyTitle) = StepImport.SavedAssembly(context, "插入 Compago 标准件");
        var folder = Path.Combine(dir, CompagoRules.Folder);

        var (swPath, sourceNote) = ResolveLocalModel(context, api, application, folder, command, customName, refresh);
        if (!insert)
        {
            return QuickOutcome.Ok(
                $"生成并转存 Compago 标准件：已放进「{CompagoRules.Folder}」，没插入。{Environment.NewLine}文件：{swPath}{sourceNote}",
                new Dictionary<string, string> { ["path"] = swPath, ["command"] = command });
        }

        context.Report("插入总装");
        var placed = StepImport.InsertComponents(context, assembly, swPath, points, fix);
        var names = placed.Select(item => $"{item.Name} 原点{ModelAccess.Format(item.Origin)}").ToList();
        var text = new StringBuilder($"插入 Compago 标准件：{Path.GetFileName(swPath)} 在「{assemblyTitle}」插了 {names.Count}/{points.Count} 个，轴 {string.Join(" / ", points.Select(p => ModelSpec.AxesText(p.Axes)).Distinct())}{(fix ? "，已固定" : string.Empty)}（总装没存）：{string.Join("；", names)}。")
            .AppendLine().Append($"文件：{swPath}{sourceNote}");
        var data = new Dictionary<string, string>
        {
            ["component"] = placed.FirstOrDefault().Name ?? string.Empty,
            ["path"] = swPath,
            ["command"] = command,
        };
        return names.Count == points.Count ? QuickOutcome.Ok(text.ToString(), data) : QuickOutcome.Fail(text + " 余下的 SolidWorks 没插进去。");
    }

    private static (string Path, string SourceNote) ResolveLocalModel(
        QuickCommandContext context,
        SolidWorksApi api,
        object application,
        string folder,
        string command,
        string? customName,
        bool refresh)
    {
        var cached = FindCached(folder, command, customName);
        var broken = cached is not null && StepImport.Broken(api, application, cached);
        if (cached is not null && !refresh && !broken)
            return (cached, "（标准件里已有，复用）");

        context.Report("调用 Compago 生成 STEP");
        var result = context.Invoke(command);
        if (!result.Success)
            throw new QuickCommandException($"Compago 生成失败：{result.Message}");

        var stepPath = CompagoRules.ExtractStepPath(result.Data, result.Message)
                       ?? throw new QuickCommandException($"Compago 没返回 STEP 路径：{result.Message}");
        var stem = CompagoRules.CachedStem(stepPath, customName, command);
        var note = broken ? "（旧版导入引用临时目录，已重建覆盖）" : refresh ? "（已重新生成覆盖）" : "（Compago 新生成）";
        string Import(string path) => StepImport.ImportStep(context, path, folder, stem);
        if (File.Exists(stepPath))
            return (Import(stepPath), note);

        context.Report("从 Compago 节点下载 STEP");
        var saved = CompagoStepTransfer.DownloadAndUse(stepPath, context.Invoke, context.Cancellation, Import);
        return (saved, note + "（远端 STEP 已下载并校验）");
    }

    private static string? FindCached(string folder, string command, string? customName)
    {
        if (!string.IsNullOrWhiteSpace(customName))
            return StepImport.Existing(folder, CompagoRules.CleanStepStem("part.step", customName));

        if (!Directory.Exists(folder))
            return null;
        var suffix = "-" + CompagoRules.CommandHash(command);
        foreach (var extension in new[] { ".SLDPRT", ".SLDASM" })
        {
            var match = Directory.EnumerateFiles(folder, "*" + suffix + extension).FirstOrDefault();
            if (match is not null)
                return match;
        }

        return null;
    }
}
