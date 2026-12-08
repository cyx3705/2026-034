using HistoryStrenua.SolidWorks;

namespace HistoryStrenua;

/// <summary>
/// STEP 导入并转存为 SolidWorks 文件、以及把零件/子装配插进活动总装的共用动作（2.1.0，蚂蚁工场 / Compago / asm.insert 共用）。
/// </summary>
internal static class StepImport
{
    // swUserPreferenceToggle_e
    private const int Enable3DInterconnect = 691;
    private const int AlwaysUseDefaultTemplates = 111;
    private const int OpenSilent = 1;

    /// <summary>文件夹里已有的同基名文件（.SLDPRT 或 .SLDASM）。</summary>
    public static string? Existing(string folder, string stem)
        => new[] { ".SLDPRT", ".SLDASM" }.Select(extension => Path.Combine(folder, stem + extension)).FirstOrDefault(File.Exists);

    /// <summary>
    /// 3D Interconnect 开着时导入的装配体只链接到 SolidWorks 临时目录 <c>swx*\IC~~\</c>，原 STEP 删掉或清临时目录就打不开。
    /// </summary>
    public static bool Broken(SolidWorksApi api, object application, string path)
        => path.EndsWith(".SLDASM", StringComparison.OrdinalIgnoreCase)
           && api.CallArray(application, "ISldWorks", "GetDocumentDependencies2", path, false, true, false)
               .OfType<string>()
               .Any(reference => reference.Contains(@"\IC~~\", StringComparison.OrdinalIgnoreCase));

    /// <summary>确认当前总装已存盘，返回总装对象与它所在的目录。</summary>
    public static (object Assembly, string Directory, string Title) SavedAssembly(QuickCommandContext context, string actionName)
    {
        var api = context.Api;
        var assembly = ModelAccess.ActiveAssembly(context);
        var assemblyPath = api.CallString(assembly, "IModelDoc2", "GetPathName");
        if (assemblyPath.Length == 0)
            throw new QuickCommandException($"{actionName}：当前总装还没存盘，定不了附属标准件文件夹放哪：先存总装（或用 strenua.model.new 新建）。");
        return (assembly, Path.GetDirectoryName(assemblyPath)!, api.CallString(assembly, "IModelDoc2", "GetTitle"));
    }

    /// <summary>确认目标 SW 路径没有正被 SolidWorks 占用，否则抛可纠正的错。</summary>
    public static void EnsureWritable(SolidWorksApi api, object application, string path)
    {
        if (api.Call(application, "ISldWorks", "GetOpenDocumentByName", path) is not null)
            throw new QuickCommandException($"文件 {path} 正被 SolidWorks 打开，无法覆盖重建：先关闭引用它的文档或另取文件名。");
    }

    /// <summary>
    /// 用 SolidWorks <c>LoadFile4</c> 导入 <paramref name="stepPath"/> 并另存进 <paramref name="folder"/>（装配体连同子件逐个另存进子目录）。
    /// 临时关闭 3D Interconnect、打开「总是使用默认模板」，完成后恢复原设置。
    /// </summary>
    public static string ImportStep(QuickCommandContext context, string stepPath, string folder, string stem, Func<string, string>? nameMapper = null)
    {
        if (!File.Exists(stepPath))
            throw new QuickCommandException($"找不到 STEP 文件：{stepPath}");
        if (!CompagoRules.IsStepFile(stepPath))
            throw new QuickCommandException($"只支持导入 .STEP / .STP 文件：{stepPath}");

        var api = context.Api;
        var application = context.Session.Application;
        var targetPart = Path.Combine(folder, stem + ".SLDPRT");
        var targetAsm = Path.Combine(folder, stem + ".SLDASM");
        EnsureWritable(api, application, targetPart);
        EnsureWritable(api, application, targetAsm);

        var interconnect = api.CallBool(application, "ISldWorks", "GetUserPreferenceToggle", Enable3DInterconnect);
        var defaults = api.CallBool(application, "ISldWorks", "GetUserPreferenceToggle", AlwaysUseDefaultTemplates);
        try
        {
            context.Report("导入 STEP");
            api.Call(application, "ISldWorks", "SetUserPreferenceToggle", Enable3DInterconnect, false);
            api.Call(application, "ISldWorks", "SetUserPreferenceToggle", AlwaysUseDefaultTemplates, true);
            var importData = api.Call(application, "ISldWorks", "GetImportFileData", stepPath);
            object?[] load = [stepPath, "r", importData, 0];
            var document = api.Call(application, "ISldWorks", "LoadFile4", load)
                           ?? throw new QuickCommandException($"SolidWorks 导入 STEP 没成（错误码 {load[3]}）：{stepPath}");
            try
            {
                Directory.CreateDirectory(folder);
                var isAssembly = api.CallInt(document, "IModelDoc2", "GetType") == SwConst.DocumentAssembly;
                if (isAssembly)
                {
                    context.Report("另存子件");
                    SaveChildren(context, document, Path.Combine(folder, stem), nameMapper);
                }

                var saved = Path.Combine(folder, stem + (isAssembly ? ".SLDASM" : ".SLDPRT"));
                SaveAs(api, document, saved);
                return saved;
            }
            finally
            {
                // 另存后标题变成新文件名，关的时候现读。
                api.CallForCleanup(application, "ISldWorks", "CloseDoc", api.CallString(document, "IModelDoc2", "GetTitle"));
            }
        }
        finally
        {
            api.CallForCleanup(application, "ISldWorks", "SetUserPreferenceToggle", Enable3DInterconnect, interconnect);
            api.CallForCleanup(application, "ISldWorks", "SetUserPreferenceToggle", AlwaysUseDefaultTemplates, defaults);
        }
    }

    /// <summary>把已经转好的 .SLDPRT / .SLDASM 零件或子装配按零件原点和三轴朝向插进活动总装。</summary>
    public static IReadOnlyList<(string Name, (double X, double Y, double Z) Origin)> InsertComponents(
        QuickCommandContext context,
        object assembly,
        string path,
        IReadOnlyList<(double[,] Axes, (double X, double Y, double Z) Origin)> points,
        bool fix)
    {
        if (!File.Exists(path))
            throw new QuickCommandException($"要插入的文件不存在：{path}");
        var api = context.Api;
        var application = context.Session.Application;
        var type = Path.GetExtension(path).Equals(".SLDASM", StringComparison.OrdinalIgnoreCase)
            ? SwConst.DocumentAssembly
            : SwConst.DocumentPart;
        var assemblyTitle = api.CallString(assembly, "IModelDoc2", "GetTitle");
        var wasOpen = api.Call(application, "ISldWorks", "GetOpenDocumentByName", path) is not null;

        // AddComponent5 要求零件已在内存里：先开（已开着就是切过去），再切回总装插；若由本步打开则在插完关掉零件窗口。
        object?[] open = [path, type, OpenSilent, string.Empty, 0, 0];
        var model = api.Call(application, "ISldWorks", "OpenDoc6", open)
                    ?? throw new QuickCommandException($"SolidWorks 没打开 {path}（错误码 {open[4]}）。");
        var modelTitle = api.CallString(model, "IModelDoc2", "GetTitle");
        var visible = api.CallBool(model, "IModelDoc2", "get_Visible");
        api.Call(application, "ISldWorks", "ActivateDoc3", assemblyTitle, false, 1, 0);
        var placed = new List<(string Name, (double X, double Y, double Z) Origin)>();
        try
        {
            foreach (var (axes, point) in points)
            {
                context.Cancellation.ThrowIfCancellationRequested();
                var component = api.Call(assembly, "IAssemblyDoc", "AddComponent5", path, 0, string.Empty, false, string.Empty, 0.0, 0.0, 0.0);
                if (component is null)
                    break;
                ModelAccess.Place(context, assembly, component, axes, point, fix);
                var name = api.CallString(component, "IComponent2", "get_Name2");
                var origin = ModelAccess.Frame(api, component).Origin;
                placed.Add((name, origin));
            }
        }
        finally
        {
            if ((!wasOpen || visible) && !ReferenceEquals(model, assembly))
                api.CallForCleanup(application, "ISldWorks", "CloseDoc", modelTitle);
            api.CallForCleanup(application, "ISldWorks", "ActivateDoc3", assemblyTitle, false, 1, 0);
        }

        api.Call(assembly, "IModelDoc2", "EditRebuild3");
        return placed;
    }

    /// <summary>导入出来的零件、子装配逐个另存到 <paramref name="folder"/>：先最深的一层（零件），再往上，总装引用随之指到新文件。</summary>
    public static void SaveChildren(QuickCommandContext context, object assembly, string folder, Func<string, string>? nameMapper = null)
    {
        var api = context.Api;
        Directory.CreateDirectory(folder);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var children = api.CallArray(assembly, "IAssemblyDoc", "GetComponents", false)
            .Select(component => (Depth: api.CallString(component, "IComponent2", "get_Name2").Count(c => c == '/'), Model: api.Call(component, "IComponent2", "GetModelDoc2")))
            .Where(child => child.Model is not null)
            .OrderByDescending(child => child.Depth)
            .ToList();
        foreach (var (_, model) in children)
        {
            context.Cancellation.ThrowIfCancellationRequested();
            var title = api.CallString(model!, "IModelDoc2", "GetTitle");
            if (!seen.Add(title))
                continue;
            var extension = api.CallInt(model!, "IModelDoc2", "GetType") == SwConst.DocumentAssembly ? ".SLDASM" : ".SLDPRT";
            var clean = CompagoRules.StripExtensions(title);
            var stem = nameMapper is not null ? nameMapper(clean) : CompagoRules.SanitizeFileName(clean);
            if (stem.Length == 0)
                stem = "part";
            var file = stem;
            for (var i = 2; !used.Add(file); i++)
                file = $"{stem}-{i}";
            SaveAs(api, model!, Path.Combine(folder, file + extension));
        }
    }

    public static void SaveAs(SolidWorksApi api, object document, string path)
    {
        object?[] save = [path, 0, SwConst.SaveSilent, null, 0, 0];
        var extension = api.Call(document, "IModelDoc2", "get_Extension")!;
        if (!api.CallBool(extension, "IModelDocExtension", "SaveAs", save) || !File.Exists(path))
            throw new QuickCommandException($"另存 {path} 没成（错误码 {save[4]}）。");
    }
}
