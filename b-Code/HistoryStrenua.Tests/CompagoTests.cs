using System.Security.Cryptography;
using System.Text.Json;
using HistoryStrenua;
using HistoryVulcan.Core.Commands;

/// <summary>Compago 与 STEP 插入规则（2.1.0）：指令规范化、路径提取、缓存命名、参数校验。</summary>
internal static partial class Tests
{
    static void TestCompagoRules()
    {
        Equal("compago.transmission.gear type=spur module_mm=2 teeth=24",
            CompagoRules.NormalizeCommand("  compago.transmission.gear type=spur module_mm=2 teeth=24 "));
        Equal("compago.transmission.gear type=spur module_mm=2 teeth=24",
            CompagoRules.NormalizeCommand("transmission.gear type=spur module_mm=2 teeth=24"));
        Equal("compago.transmission.chain chain=08B path=\"M 0,-40 L 150,-40 Z\"",
            CompagoRules.NormalizeCommand("compago.transmission.chain chain=08B path=\"M 0,-40 L 150,-40 Z\""));

        Throws(() => CompagoRules.NormalizeCommand(""), "空指令");
        Throws(() => CompagoRules.NormalizeCommand("gear"), "不完整指令名");
        Throws(() => CompagoRules.NormalizeCommand("strenua.doc.list"), "非 compago 域");
        Throws(() => CompagoRules.NormalizeCommand("compago.ui.describe"), "禁止调 ui 类");
        Throws(() => CompagoRules.NormalizeCommand("compago.render.views step_path=a.step"), "禁止调 render 类");
        Throws(() => CompagoRules.NormalizeCommand("compago.export.read file=a.step"), "下载指令不能作为生成指令");
        Throws(() => CompagoRules.NormalizeCommand("compago.transmission.gear\nstrenua.doc.save"), "禁止换行注入");

        using var doc = JsonDocument.Parse("""{"step_path":"C:\\exports\\spur-24.step","specification":{}}""");
        Equal(@"C:\exports\spur-24.step", CompagoRules.ExtractStepPath(doc.RootElement, "ok"));
        Equal(@"C:\exports\fallback.step", CompagoRules.ExtractStepPath(null, "已回读验证 spur\nC:\\exports\\fallback.step"));
        Equal<string?>(null, CompagoRules.ExtractStepPath(null, "没有路径"));

        Equal("spur-m2-z24", CompagoRules.CleanStepStem(@"C:\exports\spur-m2-z24-0123456789abcdef0123456789abcdef.step"));
        Equal("主齿轮", CompagoRules.CleanStepStem(@"C:\exports\spur.step", "主齿轮.SLDPRT"));

        var hashA = CompagoRules.CachedStem(@"C:\exports\spur-0123456789abcdef0123456789abcdef.step", null, "compago.transmission.gear type=spur module_mm=2 teeth=24");
        var hashB = CompagoRules.CachedStem(@"C:\exports\spur-0123456789abcdef0123456789abcdef.step", null, "compago.transmission.gear type=spur module_mm=2 teeth=24 keyway=true");
        True(hashA != hashB, "不同参数不能撞缓存文件名");
        Equal("主齿轮", CompagoRules.CachedStem(@"C:\exports\spur.step", "主齿轮", "any"));
    }

    static void TestCompagoDownload()
    {
        const string file = "gear-0123456789abcdef0123456789abcdef.step";
        const string source = "/var/lib/compago/exports/" + file;
        var parts = new[] { new byte[] { 1, 3, 5 }, new byte[] { 4, 2 } };
        var content = parts.SelectMany(bytes => bytes).ToArray();
        var hash = Convert.ToHexString(SHA256.HashData(content));
        var requests = new List<string>();
        var tempPath = CompagoStepTransfer.DownloadAndUse(source, Invoke, default, path =>
        {
            Equal(file, Path.GetFileName(path));
            True(File.ReadAllBytes(path).SequenceEqual(content), "SolidWorks 导入前必须拿到完整本机文件。");
            return path;
        });
        True(requests.SequenceEqual(new[]
        {
            $"compago.export.read file={file} offset=0",
            $"compago.export.read file={file} offset=3",
        }), "只请求文件名，并按已经收到的字节数取下一块。");
        True(!Directory.Exists(Path.GetDirectoryName(tempPath)), "导入结束后清理暂存目录。");

        Reject(_ => Reply(0, content.Length, content, new string('0', 64)), "SHA-256");
        Reject(command => command.EndsWith("offset=0", StringComparison.Ordinal)
            ? Reply(0, content.Length, parts[0], hash)
            : Reply(1, content.Length, parts[1], null), "偏移");
        Reject(_ => CommandResult.Fail("远端节点离线"), "远端节点离线");

        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        try
        {
            CompagoStepTransfer.DownloadAndUse(source, _ => throw new InvalidOperationException("取消后不能再请求。"),
                cancel.Token, _ => false);
            throw new InvalidOperationException("应传播取消。");
        }
        catch (OperationCanceledException) { }

        CommandResult Invoke(string command)
        {
            requests.Add(command);
            return requests.Count == 1
                ? Reply(0, content.Length, parts[0], hash)
                : Reply(3, content.Length, parts[1], null);
        }

        static CommandResult Reply(long offset, long length, byte[] bytes, string? sha256)
            => CommandResult.Ok("chunk", JsonSerializer.SerializeToElement(new { offset, length, bytes, sha256 }));

        static void Reject(Func<string, CommandResult> invoke, string expected)
        {
            try
            {
                CompagoStepTransfer.DownloadAndUse<bool>(source, invoke, default,
                    _ => throw new InvalidOperationException("下载失败时不得导入。"));
                throw new InvalidOperationException("应拒绝无效下载。");
            }
            catch (QuickCommandException error)
            {
                True(error.Message.Contains(expected, StringComparison.Ordinal), error.Message);
            }
        }
    }

    static void TestCompagoInsertBinding()
    {
        var registry = Registry();
        True(registry.TryGet("strenua.compago.insert", out var descriptor), "未注册 strenua.compago.insert");
        var insert = QuickCommands.All.Single(command => command.CommandName == "strenua.compago.insert");

        var bound = insert.Bind!(new CommandContext(descriptor!, new Dictionary<string, string>
        {
            ["command"] = "transmission.gear type=spur module_mm=2 teeth=24",
            ["at"] = "0,0,0;100,0,0",
            ["axes"] = "X,-Z,Y",
            ["fix"] = "否",
        }, "test", null, default));
        True(bound is not null, "有效 compago.insert 参数应能绑定");

        Throws(() => insert.Bind!(new CommandContext(descriptor!, new Dictionary<string, string>
        {
            ["command"] = "strenua.asm.save",
        }, "test", null, default)), "拒绝非 compago 指令");

        Throws(() => insert.Bind!(new CommandContext(descriptor!, new Dictionary<string, string>
        {
            ["command"] = "compago.transmission.gear type=spur module_mm=2 teeth=24",
            ["at"] = "0,0,0",
            ["matrix"] = "1,0,0,0,1,0,0,0,1,0,0,0",
        }, "test", null, default)), "matrix 与 at 互斥");

        Throws(() => insert.Bind!(new CommandContext(descriptor!, new Dictionary<string, string>
        {
            ["command"] = "compago.transmission.gear type=spur module_mm=2 teeth=24",
            ["axes"] = "X,Z,Y",
        }, "test", null, default)), "左手系拒绝");
    }

    static void TestAsmInsertStepBinding()
    {
        var registry = Registry();
        True(registry.TryGet("strenua.asm.insert", out var descriptor), "未注册 strenua.asm.insert");
        var asmInsert = QuickCommands.All.Single(command => command.CommandName == "strenua.asm.insert");

        var boundStep = asmInsert.Bind!(new CommandContext(descriptor!, new Dictionary<string, string>
        {
            ["path"] = @"C:\models\gear.step",
            ["at"] = "0,0,0",
        }, "test", null, default));
        True(boundStep is not null, "asm.insert 应接收 .step");

        var boundStp = asmInsert.Bind!(new CommandContext(descriptor!, new Dictionary<string, string>
        {
            ["path"] = @"C:\models\chain.STP",
            ["at"] = "10,20,30",
        }, "test", null, default));
        True(boundStp is not null, "asm.insert 应接收 .STP");

        Throws(() => asmInsert.Bind!(new CommandContext(descriptor!, new Dictionary<string, string>
        {
            ["path"] = @"C:\models\part.igs",
            ["at"] = "0,0,0",
        }, "test", null, default)), "非支持的扩展名应拒绝");
    }
}
