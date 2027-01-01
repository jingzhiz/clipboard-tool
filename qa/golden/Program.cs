using System.Text;
using System.Text.Json;
using ClipboardBridge.Golden;

namespace ClipboardBridge.Golden;

public static class Program
{
    private const string EncodeFile = "encode_cases.json";
    private const string ParseFile = "parse_cases.json";
    private const string AssembleFile = "assemble_cases.json";
    private const string ManifestFile = "manifest.json";
    private const string DefaultOut = "desktop/src-tauri/crates/clip-core/tests/fixtures";
    private const string DefaultMirror = "qa/golden/generated";
    private static readonly UTF8Encoding Utf8 = new(false);
    private static readonly GoldenOptions Options = new();

    public static int Main(string[] args)
    {
        Console.OutputEncoding = Utf8;
        try
        {
            return Run(args);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("ERROR: " + ex.Message);
            return 1;
        }
    }

    private static int Run(string[] args)
    {
        if (args.Length == 0 || IsHelp(args[0]))
        {
            PrintHelp();
            return 0;
        }
        return args[0].ToLowerInvariant() switch
        {
            "generate" => Generate(args.Skip(1).ToArray()),
            "self-check" => SelfCheck(),
            "verify" => VerifyCommand(args.Skip(1).ToArray()),
            "verify-parts" => VerifyPartsCommand(args.Skip(1).ToArray()),
            _ => throw new ArgumentException($"未知命令 {args[0]}；运行 --help 查看用法。"),
        };
    }

    private static bool IsHelp(string s) => s is "--help" or "-h" or "help" or "/?";

    private static void PrintHelp()
    {
        Console.WriteLine(
            """
            ClipboardBridge golden fixtures / 旧 C# 互操作校验器

            用法（在仓库根执行；也可 dotnet run --project qa/golden -- <命令>）：
              dotnet run --project qa/golden -- generate [--out DIR] [--mirror DIR] [--no-mirror]
                  用旧 C# Core 实产 encode/parse/assemble fixtures + manifest，写 core tests/fixtures 与 qa 副本。
              dotnet run --project qa/golden -- self-check
                  生成到内存（不写盘），自检 fixture 结构、C# 往返、校验器正反例。
              dotnet run --project qa/golden -- verify <FILE|->
                  从 JSON（"-" 或省略为 stdin）读取 Rust 输出并用旧 C# 解码/组装/比对 payload。
                  {"exports":[{"id":"enc.text.small-ascii","kind":"T","name":"","payloadBase64":"aGVsbG8=","parts":["@@XCB1|..."]}]}
              dotnet run --project qa/golden -- verify-parts [FILE|-] --kind F|I|T [--name TEXT]
                   (--payload-base64 BASE64 | --payload-text TEXT)
                  每行一个 Rust 产出的信封；FILE 可为 JSON 字符串数组；stdin 用 "-" 或省略。

            退出码：0 = 通过；1 = 用法/内部错误；2 = 至少一个互操作校验失败。
            """);
    }

    private static string[] WriteDataFiles(EncodeFixture encode, ParseFixture parse, AssembleFixture assemble)
    {
        var manifest = BuildManifest(encode, parse, assemble);
        return new[]
        {
            EncodeFile, JsonSerializer.Serialize(encode, Options.Json),
            ParseFile, JsonSerializer.Serialize(parse, Options.Json),
            AssembleFile, JsonSerializer.Serialize(assemble, Options.Json),
            ManifestFile, JsonSerializer.Serialize(manifest, Options.Json),
        };
    }

    private static int Generate(string[] args)
    {
        var root = GoldenGenerator.FindRepoRoot();
        var outDir = Path.Combine(root, DefaultOut);
        var mirrorDir = Path.Combine(root, DefaultMirror);
        var writeMirror = true;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--out" when i + 1 < args.Length:
                    outDir = Path.GetFullPath(args[++i]); break;
                case "--mirror" when i + 1 < args.Length:
                    mirrorDir = Path.GetFullPath(args[++i]); break;
                case "--no-mirror":
                    writeMirror = false; break;
                default:
                    throw new ArgumentException("generate 未知或不完整参数：" + args[i]);
            }
        }

        var (encode, parse, assemble) = GoldenGenerator.BuildAll();
        var pairs = WriteDataFiles(encode, parse, assemble);
        Directory.CreateDirectory(outDir);
        if (writeMirror) Directory.CreateDirectory(mirrorDir);
        // Do not leave stale JSON from an older schema when regenerating a directory.
        foreach (var dir in writeMirror ? new[] { outDir, mirrorDir } : new[] { outDir })
        {
            foreach (var stale in Directory.GetFiles(dir, "*.json"))
            {
                var name = Path.GetFileName(stale);
                if (!pairs.Where((_, idx) => idx % 2 == 0).Contains(name)) File.Delete(stale);
            }
        }
        for (var i = 0; i < pairs.Length; i += 2)
        {
            var bytes = Utf8.GetBytes(pairs[i + 1] + "\n");
            File.WriteAllBytes(Path.Combine(outDir, pairs[i]), bytes);
            if (writeMirror) File.WriteAllBytes(Path.Combine(mirrorDir, pairs[i]), bytes);
        }
        Console.WriteLine($"OK: encode={encode.Cases.Count}, parse={parse.Cases.Count}, "
            + $"lookalike={parse.LookalikeCases.Count}, assemble={assemble.Cases.Count} "
            + $"({assemble.Cases.Sum(c => c.Steps.Count)} steps)");
        Console.WriteLine("fixtures: " + outDir);
        if (writeMirror) Console.WriteLine("mirror:   " + mirrorDir);
        return 0;
    }

    private static Manifest BuildManifest(EncodeFixture encode, ParseFixture parse, AssembleFixture assemble)
    {
        var outputs = new (string Name, string Schema, int Cases, string Json)[]
        {
            (EncodeFile, GoldenGenerator.EncodeSchema, encode.Cases.Count, JsonSerializer.Serialize(encode, Options.Json)),
            (ParseFile, GoldenGenerator.ParseSchema, parse.Cases.Count, JsonSerializer.Serialize(parse, Options.Json)),
            (AssembleFile, GoldenGenerator.AssembleSchema, assemble.Cases.Count, JsonSerializer.Serialize(assemble, Options.Json)),
        };
        var p = encode.Provenance;
        var notes = new List<string>
        {
            "error / message / exceptionType / parseError 是旧实现的诊断文本，仅供定位，不是跨语言逐字协议；accepted、字段语义、addOutcome、result 字段必须一致。",
            "C# TryParse 对 D 只检查非空和 base64url 字母表，不检查长度或尾比特；解码/解压/校验在 AddPart 补齐时发生。",
            "严格 Rust base64url 实现可能拒绝旧 C# 宽松接受的未使用尾比特（parse.valid.data-noncanonical-tail、parse.valid.name-noncanonical-tail、assemble.data.base64-noncanonical-tail-bits）；这些用例带 compatibilityClass=csharp_accepts_strict_rust_may_reject，不计作兼容失败，应当有意识地记录偏差。",
            "gzip 压缩字节由运行时产生，可能随 .NET/zlib/Rust 版本变化；不应要求 Rust 编码器逐字符复现 C# 的 D，只用这些固定向量测试 Rust 能否解码旧端和旧端能否解码 Rust 端。",
            "ID 每次生成随机（16 位小写 hex），所以重新 generate 的 JSON 字节会变化；未使用 deterministic ID 注入，避免改动业务源。",
            "N=128 是正常上限；N=129 等越界用例的期望取决于旧 C# 实际在 TryParse 还是 AddPart 拒绝，见内联期望。",
        };
        var trailing = assemble.Cases.FirstOrDefault(c => c.CompatibilityClass == GoldenGenerator.StrictRustHint
            && c.Id.Contains("gzip-trailing"));
        if (trailing != null)
            notes.Add("旧 C# 的 GZipStream 接受合法 gzip 后附加字节（assemble.data.gzip-trailing-bytes = 完成）；严格 Rust gzip 可拒绝并记为已知偏差。");
        var truncated = assemble.Cases.FirstOrDefault(c => c.CompatibilityClass == GoldenGenerator.StrictRustHint
            && c.Id.Contains("gzip-truncated"));
        if (truncated != null)
            notes.Add("旧 C# 的 GZipStream 接受尾部被截掉 4 字节（缺 ISIZE）的 gzip（assemble.data.gzip-truncated-trailer = 完成）；严格 Rust gzip 可拒绝并记为已知偏差。");
        return new Manifest
        {
            Schema = "clipboardbridge.golden.manifest.v1",
            Generator = p.Generator,
            SourceCommit = p.SourceCommit,
            Runtime = p.Runtime,
            GeneratedAtUtc = p.GeneratedAtUtc,
            Files = outputs.Select(f =>
            {
                var bytes = Utf8.GetBytes(f.Json + "\n");
                return new ManifestFile
                {
                    Name = f.Name, SchemaVersion = f.Schema, Cases = f.Cases, Bytes = bytes.Length,
                    Sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant(),
                };
            }).ToList(),
            Counts = new Dictionary<string, int>
            {
                ["encodeCases"] = encode.Cases.Count,
                ["encodeParts"] = encode.Cases.Sum(c => c.Parts.Count),
                ["parseCases"] = parse.Cases.Count,
                ["parseAccepted"] = parse.Cases.Count(c => c.Expect.Accepted),
                ["parseRejected"] = parse.Cases.Count(c => !c.Expect.Accepted),
                ["parseLookalikeCases"] = parse.LookalikeCases.Count,
                ["assembleCases"] = assemble.Cases.Count,
                ["assembleSteps"] = assemble.Cases.Sum(c => c.Steps.Count),
                ["compatibilityClassCases"] = parse.Cases.Count(c => c.CompatibilityClass != null)
                    + assemble.Cases.Count(c => c.CompatibilityClass != null),
            },
            CompatibilityNotes = notes,
            CoverageNotes = new List<string>
            {
                "1×1 PNG 为真实透明 RGBA PNG；1×1 JPEG 为真实基线 JPEG，二者均由 Pillow 生成后固定为字节常量。",
                "未生成真实 128 MiB 大信封（避免仓库和测试内存膨胀）；SZ 上限用解析边界测试，zip 炸弹/尺寸不符用 4 KiB 小样本+伪造声明测试。",
                "协议层 golden 不覆盖：图片重编码/透明填充/超限提示、剪贴板、文件系统落盘、清理策略、UI。它们属于平台层/应用层/人工验收。",
                "设置 golden 未包含在本交付范围（可选扩展）；设置兼容由 clip-core 单元测试与 Windows 手工升级测试覆盖。",
                "旧 C# EnvelopeAssembler 不做跨重启持久化，不能从 golden 推导重启续传；该行为由应用层会话/幂等策略的单测与 E2E 覆盖。",
            },
        };
    }

    private static int SelfCheck()
    {
        var (encode, parse, assemble) = GoldenGenerator.BuildAll();
        var pairs = WriteDataFiles(encode, parse, assemble);
        var jsonMap = new Dictionary<string, string>();
        for (var i = 0; i < pairs.Length; i += 2) jsonMap[pairs[i]] = pairs[i + 1];
        // Round-trip every emitted fixture through System.Text.Json.
        var encBack = JsonSerializer.Deserialize<EncodeFixture>(jsonMap[EncodeFile], Options.Json);
        var parseBack = JsonSerializer.Deserialize<ParseFixture>(jsonMap[ParseFile], Options.Json);
        var asmBack = JsonSerializer.Deserialize<AssembleFixture>(jsonMap[AssembleFile], Options.Json);
        if (encBack.Cases.Count != encode.Cases.Count || parseBack.Cases.Count != parse.Cases.Count
            || parseBack.LookalikeCases.Count != parse.LookalikeCases.Count
            || asmBack.Cases.Count != assemble.Cases.Count)
            throw new InvalidOperationException("fixture JSON 往返后条目数不一致");

        // Feed an exports manifest made only from encode outputs to the same
        // entry point external Rust teams will use.
        var exportsJson = JsonSerializer.Serialize(new
        {
            exports = encode.Cases.Select(c => new
            {
                id = c.Id, kind = c.Kind, name = c.Name, payloadBase64 = c.PayloadBase64, parts = c.Parts,
            }),
        }, Options.Json);
        var exportReport = GoldenVerifier.VerifyManifestText(exportsJson);
        if (!exportReport.Ok || exportReport.Passed != encode.Cases.Count)
            throw new InvalidOperationException("校验器导出批次失败：" + string.Join(" | ", exportReport.Errors));
        foreach (var c in encode.Cases)
        {
            var r = GoldenVerifier.VerifyParts(c.Kind, c.Name, Convert.FromBase64String(c.PayloadBase64), c.Parts);
            if (!r.Ok) throw new InvalidOperationException($"直接校验 {c.Id} 失败：{string.Join(" | ", r.Errors)}");
        }

        // Negative control 1: a wrong payload must fail even though the
        // envelope itself was produced by the old encoder.
        var first = encode.Cases.First(c => c.PayloadLength > 0);
        var wrongPayload = Convert.FromBase64String(first.PayloadBase64);
        wrongPayload[0] ^= 0xFF;
        if (GoldenVerifier.VerifyParts(first.Kind, first.Name, wrongPayload, first.Parts).Ok)
            throw new InvalidOperationException("校验器负例失败：错误 payload 被判为通过");
        var wrongName = GoldenVerifier.VerifyParts(first.Kind, first.Name + "-wrong",
            Convert.FromBase64String(first.PayloadBase64), first.Parts);
        if (wrongName.Ok) throw new InvalidOperationException("校验器负例失败：错误 name 被判为通过");
        if (GoldenVerifier.VerifyManifestText("{ this is not json").Ok)
            throw new InvalidOperationException("校验器负例失败：坏 JSON 被判为通过");
        var badManifest = JsonSerializer.Serialize(new
        {
            exports = new[] { new { id = first.Id, kind = first.Kind, name = first.Name,
                payloadBase64 = first.PayloadBase64, parts = new[] { first.Parts[0] + "。" } } },
        }, Options.Json);
        if (GoldenVerifier.VerifyManifestText(badManifest).Ok)
            throw new InvalidOperationException("校验器负例失败：篡改的信封被判为通过");

        var manifest = BuildManifest(encode, parse, assemble);
        Console.WriteLine("self-check OK");
        Console.WriteLine($"  encode: {encode.Cases.Count} cases / {encode.Cases.Sum(c => c.Parts.Count)} parts");
        Console.WriteLine($"  parse:  {parse.Cases.Count} cases ({parse.Cases.Count(c => c.Expect.Accepted)} accepted, "
            + $"{parse.Cases.Count(c => !c.Expect.Accepted)} rejected) + {parse.LookalikeCases.Count} lookalike");
        Console.WriteLine($"  assemble: {assemble.Cases.Count} cases / {assemble.Cases.Sum(c => c.Steps.Count)} steps");
        Console.WriteLine($"  compatibilityClass: {manifest.Counts["compatibilityClassCases"]} documented deviation cases");
        Console.WriteLine($"  verifier: exports {exportReport.Passed}/{exportReport.Total}; negative controls rejected");
        return 0;
    }

    private static int VerifyCommand(string[] args)
    {
        if (args.Length > 1) throw new ArgumentException("verify 只需要一个 FILE（或省略/- 读 stdin）");
        var path = args.Length == 0 ? "-" : args[0];
        var text = path == "-" ? ReadStdin() : File.ReadAllText(path, Utf8);
        var report = GoldenVerifier.VerifyManifestText(text);
        foreach (var e in report.Errors) Console.Error.WriteLine("FAIL " + e);
        if (!report.Ok)
        {
            Console.Error.WriteLine($"FAILED: {report.Passed}/{report.Total} 个 Rust 输出通过旧 C# 校验");
            return 2;
        }
        Console.WriteLine($"OK: {report.Passed}/{report.Total} 个 Rust 输出通过旧 C# 解码、组装、kind/name/payload 比对");
        return 0;
    }

    private static int VerifyPartsCommand(string[] args)
    {
        string kind = null, name = "", payloadBase64 = null, payloadText = null, file = null;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--kind" when i + 1 < args.Length: kind = args[++i]; break;
                case "--name" when i + 1 < args.Length: name = args[++i]; break;
                case "--payload-base64" when i + 1 < args.Length: payloadBase64 = args[++i]; break;
                case "--payload-text" when i + 1 < args.Length: payloadText = args[++i]; break;
                case "-" when file == null: file = "-"; break;
                default:
                    if (args[i].StartsWith("-", StringComparison.Ordinal) && args[i] != "-")
                        throw new ArgumentException("verify-parts 未知或不完整参数：" + args[i]);
                    if (file != null) throw new ArgumentException("verify-parts 只接受一个输入文件");
                    file = args[i];
                    break;
            }
        }
        if (kind == null) throw new ArgumentException("verify-parts 缺少 --kind F|I|T");
        if ((payloadBase64 == null) == (payloadText == null))
            throw new ArgumentException("verify-parts 必须且只能提供 --payload-base64 或 --payload-text");
        var payload = payloadText != null ? Utf8.GetBytes(payloadText) : Convert.FromBase64String(payloadBase64);
        var text = file == null || file == "-" ? ReadStdin() : File.ReadAllText(file, Utf8);
        var parts = ReadParts(text);
        var report = GoldenVerifier.VerifyParts(kind, name, payload, parts);
        foreach (var e in report.Errors) Console.Error.WriteLine("FAIL " + e);
        if (!report.Ok)
        {
            Console.Error.WriteLine("FAILED: Rust 输出未通过旧 C# 端到端校验");
            return 2;
        }
        Console.WriteLine($"OK: {parts.Count} 个 Rust 信封块经旧 C# TryParse/EnvelopeAssembler 组装，kind/name/payload 一致");
        return 0;
    }

    private static List<string> ReadParts(string text)
    {
        var trimmed = text.TrimStart();
        if (trimmed.StartsWith("[", StringComparison.Ordinal))
        {
            var arr = JsonSerializer.Deserialize<string[]>(text) ?? Array.Empty<string>();
            return arr.ToList();
        }
        return text.Replace("\r\n", "\n").Split('\n').Where(l => !string.IsNullOrWhiteSpace(l)).ToList();
    }

    private static string ReadStdin()
    {
        using var reader = new StreamReader(Console.OpenStandardInput(), Utf8, detectEncodingFromByteOrderMarks: false);
        return reader.ReadToEnd();
    }
}
