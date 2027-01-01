using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using ClipboardBridge.Core;

namespace ClipboardBridge.Golden;

/// <summary>
/// Produces golden fixtures by CALLING the old C# implementation. Expected
/// values are never hand-derived: the generator executes TryParse/AddPart and
/// records what happened. Rejected parse cases are asserted to be rejected.
/// </summary>
public static class GoldenGenerator
{
    public const string SourceCommit = "c08e8886f19276d8e43aada70a337ee0a1342381";
    public const string EncodeSchema = "clipboardbridge.golden.encode.v1";
    public const string ParseSchema = "clipboardbridge.golden.parse.v1";
    public const string AssembleSchema = "clipboardbridge.golden.assemble.v1";
    public const string StrictRustHint = "csharp_accepts_strict_rust_may_reject";

    private const string Prefix = "@@XCB1|";
    private static readonly UTF8Encoding Utf8 = new(false);
    private static readonly string[] SourcePaths =
    {
        "src/ClipboardBridge.Core/Models.cs",
        "src/ClipboardBridge.Core/EnvelopeCodec.cs",
        "src/ClipboardBridge.Core/EnvelopeAssembler.cs",
        "src/ClipboardBridge.Core/AppSettings.cs",
        "src/ClipboardBridge.Core/JsonSyntaxValidator.cs",
        "src/ClipboardBridge.Core/SettingsStore.cs",
    };

    private static readonly string GeneratedAtUtc = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");

    public static string FindRepoRoot()
    {
        foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            var dir = new DirectoryInfo(start);
            while (dir != null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "src", "ClipboardBridge.Core", "EnvelopeCodec.cs"))
                    && File.Exists(Path.Combine(dir.FullName, "docs", "CONTRACTS.md")))
                    return dir.FullName;
                dir = dir.Parent;
            }
        }
        throw new InvalidOperationException("找不到仓库根目录（需含 src/ClipboardBridge.Core 与 docs/CONTRACTS.md）。");
    }

    public static Provenance MakeProvenance()
    {
        var root = FindRepoRoot();
        return new Provenance
        {
            Generator = "qa/golden (net8.0 console linking the old C# Core sources verbatim)",
            SourceCommit = SourceCommit,
            Runtime = RuntimeInformation.FrameworkDescription,
            Os = RuntimeInformation.OSDescription,
            GeneratedAtUtc = GeneratedAtUtc,
            SourceFiles = SourcePaths.Select(rel => new SourceFileHash
            {
                Path = rel,
                Sha256 = Sha256Hex(File.ReadAllBytes(Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar)))),
            }).ToList(),
        };
    }

    public static (EncodeFixture Encode, ParseFixture Parse, AssembleFixture Assemble) BuildAll()
    {
        var encode = BuildEncode();
        var parse = BuildParse(encode);
        var assemble = BuildAssemble(encode);
        return (encode, parse, assemble);
    }

    // ---------------------------------------------------------------------
    // ENCODE
    // ---------------------------------------------------------------------
    private static EncodeFixture BuildEncode()
    {
        var cases = new List<EncodeCase>();

        void Add(string id, string description, TransferKind kind, string name, byte[] payload,
            int thresholdChars = 0, int maxPayloadChars = 0, int? singleEnvelopeChars = null,
            int? expectedParts = null)
        {
            cases.Add(MakeEncodeCase(id, description, kind, name, payload, thresholdChars,
                maxPayloadChars, singleEnvelopeChars, expectedParts));
        }

        var png1x1 = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR4nGNgYGBgAAAABQABpfZFQAAAAABJRU5ErkJggg==");
        var jpeg1x1 = Convert.FromBase64String(
            "/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAMCAgMCAgMDAwMEAwMEBQgFBQQEBQoHBwYIDAoMDAsKCwsNDhIQDQ4RDgsLEBYQERMUFRUVDA8XGBYUGBIUFRT/2wBDAQMEBAUEBQkFBQkUDQsNFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBQUFBT/wAARCAABAAEDASIAAhEBAxEB/8QAHwAAAQUBAQEBAQEAAAAAAAAAAAECAwQFBgcICQoL/8QAtRAAAgEDAwIEAwUFBAQAAAF9AQIDAAQRBRIhMUEGE1FhByJxFDKBkaEII0KxwRVS0fAkM2JyggkKFhcYGRolJicoKSo0NTY3ODk6Q0RFRkdISUpTVFVWV1hZWmNkZWZnaGlqc3R1dnd4eXqDhIWGh4iJipKTlJWWl5iZmqKjpKWmp6ipqrKztLW2t7i5usLDxMXGx8jJytLT1NXW19jZ2uHi4+Tl5ufo6erx8vP09fb3+Pn6/8QAHwEAAwEBAQEBAQEBAQAAAAAAAAECAwQFBgcICQoL/8QAtREAAgECBAQDBAcFBAQAAQJ3AAECAxEEBSExBhJBUQdhcRMiMoEIFEKRobHBCSMzUvAVYnLRChYkNOEl8RcYGRomJygpKjU2Nzg5OkNERUZHSElKU1RVVldYWVpjZGVmZ2hpanN0dXZ3eHl6goOEhYaHiImKkpOUlZaXmJmaoqOkpaanqKmqsrO0tba3uLm6wsPExcbHyMnK0tPU1dbX2Nna4uPk5ebn6Onq8vP09fb3+Pn6/9oADAMBAAIRAxEAPwD9U6KKKAP/2Q==");

        Add("enc.text.small-ascii", "小文本（ASCII、换行）", TransferKind.Text, "",
            Utf8.GetBytes("hello, clipboard bridge\n"));
        Add("enc.text.unicode", "多语言文本（中文、emoji、CRLF、制表符）", TransferKind.Text, "",
            Utf8.GetBytes("剪贴桥 🚀\r\n第二行\tend"));
        Add("enc.text.empty", "空文本（payload 0 字节）", TransferKind.Text, "", Array.Empty<byte>());
        Add("enc.text.repeated", "高压缩比：重复文本 256 次", TransferKind.Text, "",
            Utf8.GetBytes(string.Concat(Enumerable.Repeat("剪贴桥 ClipboardBridge 0123456789\n", 256))));

        Add("enc.files.random-4k-single", "随机字节 4 KiB，单文件载荷", TransferKind.Files,
            "随机 4 KiB.bin", DeterministicBytes("random-4k", 4096));
        Add("enc.files.empty-name", "合法空名 F（NM 为空串，不同于缺少 NM）", TransferKind.Files,
            "", DeterministicBytes("files-empty-name", 17));
        Add("enc.files.unicode-name", "中文、全角括号、emoji、空格文件名", TransferKind.Files,
            "资料 包（终版）📦.zip", DeterministicBytes("unicode-name", 257));
        Add("enc.files.long-name", "超长 UTF-8 名（90 个汉字+emoji+空格，>255 字节；仅协议元数据）", TransferKind.Files,
            "超长文件名_" + new string('汉', 90) + "📎   .txt", DeterministicBytes("long-name", 64));
        Add("enc.name.metadata-characters", "名字含 NUL/制表符/斜杠/冒号/..（仅编码元数据，不代表可落盘路径）", TransferKind.Text,
            "a/b\\c:d\0..\t.txt", Utf8.GetBytes("metadata only"));
        Add("enc.files.zeros-8k", "8 KiB 全零，验证 gzip 高压缩比且字节完整", TransferKind.Files,
            "全零 8KiB.bin", new byte[8192]);

        Add("enc.image.png-1x1", "真实 1×1 RGBA 透明 PNG（70 字节）", TransferKind.Image,
            "像素 1×1.png", png1x1);
        Add("enc.image.jpeg-1x1", "真实 1×1 RGB JPEG（631 字节）", TransferKind.Image,
            "照片 1×1.jpg", jpeg1x1);

        // A payload whose gzip+base64url D has an even length, so the C#
        // "maxPayloadChars >= D.Length => D.Length / 2" override really gives two parts.
        TransferPackage thresholdPkg = null;
        EnvelopePart thresholdSingle = null;
        for (var len = 128; len <= 4096; len++)
        {
            var candidate = Package(TransferKind.Files, "阈值 边界.bin", DeterministicBytes($"threshold-{len}", len));
            var inspected = EncodeAndInspect(candidate);
            if (inspected.Part.Data.Length >= 4 && inspected.Part.Data.Length % 2 == 0)
            {
                thresholdPkg = candidate;
                thresholdSingle = inspected.Part;
                break;
            }
        }
        if (thresholdPkg == null) throw new InvalidOperationException("找不到偶数字符长度的阈值基准载荷。");
        var thresholdL = thresholdSingle.Raw.Length;
        var dataLen = thresholdSingle.Data.Length;
        var thresholdDesc = $"阈值基准：payload {thresholdPkg.Payload.Length} B，gzip+base64url D={dataLen} 字符，完整单块信封 {thresholdL} 字符";

        Add("enc.threshold.base-single", thresholdDesc + "；threshold=0", TransferKind.Files,
            thresholdPkg.Name, thresholdPkg.Payload, 0, 0, null, 1);
        Add("enc.threshold.equal", thresholdDesc + "；threshold=L 恰好等于，max=64 仍必须单块", TransferKind.Files,
            thresholdPkg.Name, thresholdPkg.Payload, thresholdL, 64, thresholdL, 1);
        Add("enc.threshold.plus-one", thresholdDesc + "；threshold=L+1，必须单块", TransferKind.Files,
            thresholdPkg.Name, thresholdPkg.Payload, thresholdL + 1, 64, thresholdL, 1);
        Add("enc.threshold.minus-one", thresholdDesc + "；threshold=L-1 超过 1 字符，按 max=64 正常分块", TransferKind.Files,
            thresholdPkg.Name, thresholdPkg.Payload, thresholdL - 1, 64, thresholdL, null);
        Add("enc.threshold.force-two-max-covers-data",
            thresholdDesc + "；threshold=L-1，maxPayloadChars=D.Length（>= 触发减半；偶数 D 得 2 块）",
            TransferKind.Files, thresholdPkg.Name, thresholdPkg.Payload, thresholdL - 1, dataLen, thresholdL, 2);
        Add("enc.multi.two-parts-explicit-max",
            thresholdDesc + "；threshold=1，maxPayloadChars=ceil(D.Length/2) → 两块",
            TransferKind.Files, thresholdPkg.Name, thresholdPkg.Payload, 1, (dataLen + 1) / 2, null, 2);

        // N=128 is the largest legal part count. Find random payload bytes
        // whose D length is a multiple of 128; no fixture payload is truncated.
        TransferPackage n128Pkg = null;
        EnvelopePart n128Single = null;
        for (var seed = 0; seed < 32 && n128Pkg == null; seed++)
        {
            for (var len = 96; len <= 2048; len++)
            {
                var candidate = Package(TransferKind.Files, "块数上限 128.bin",
                    DeterministicBytes($"n128-{seed}-{len}", len));
                var inspected = EncodeAndInspect(candidate);
                var d = inspected.Part.Data.Length;
                if (d < 128 || d % 128 != 0) continue;
                var encoded = EnvelopeCodec.EncodeParts(candidate, 1, d / 128);
                if (encoded.Count == 128)
                {
                    n128Pkg = candidate;
                    n128Single = inspected.Part;
                    break;
                }
            }
        }
        if (n128Pkg == null) throw new InvalidOperationException("找不到恰好 128 块的基准载荷。");
        var n128DataLen = n128Single.Data.Length;
        Add("enc.multi.n128-max", $"块数上限 N=128 合法：payload {n128Pkg.Payload.Length} B，D={n128DataLen} 字符，threshold=1，每块 ≤{n128DataLen / 128} 字符",
            TransferKind.Files, n128Pkg.Name, n128Pkg.Payload, 1, n128DataLen / 128, null, 128);

        return new EncodeFixture
        {
            Schema = EncodeSchema,
            Description = "由旧 C# EnvelopeCodec.EncodeParts 实产；ID 每次随机，测试应比较字段/字节/块数，不要整串相等。所有值按 UTF-8 字符计。",
            Provenance = MakeProvenance(),
            Cases = cases,
        };
    }

    private static EncodeCase MakeEncodeCase(string id, string description, TransferKind kind, string name,
        byte[] payload, int thresholdChars, int maxPayloadChars, int? singleEnvelopeChars, int? expectedParts)
    {
        var package = Package(kind, name, payload);
        var single = EncodeAndInspect(package);
        if (single.Part.Kind != kind || single.Part.Name != name)
            throw new InvalidOperationException($"编码基准字段不符：{id}");
        var parts = EnvelopeCodec.EncodeParts(package, thresholdChars, maxPayloadChars);
        if (parts == null || parts.Count == 0) throw new InvalidOperationException($"编码未返回块：{id}");
        if (expectedParts.HasValue && parts.Count != expectedParts.Value)
            throw new InvalidOperationException($"{id}: 期望 {expectedParts.Value} 块，C# 实产 {parts.Count} 块");
        if (singleEnvelopeChars.HasValue && single.Raw.Length != singleEnvelopeChars.Value)
            throw new InvalidOperationException($"{id}: 单块长度与记录不一致");
        AssertAllAssemble(package, parts);
        return new EncodeCase
        {
            Id = id,
            Description = description,
            Kind = KindChar(kind).ToString(),
            Name = name,
            PayloadBase64 = Convert.ToBase64String(payload),
            PayloadSha256 = Sha256Hex(payload),
            PayloadLength = payload.Length,
            ThresholdChars = thresholdChars,
            MaxPayloadChars = maxPayloadChars,
            EncodedDataChars = single.Part.Data.Length,
            SingleEnvelopeChars = singleEnvelopeChars,
            ExpectedAssembledPayloadSha256 = Sha256Hex(payload),
            Parts = parts,
        };
    }

    private static void AssertAllAssemble(TransferPackage package, List<string> parts)
    {
        var assembler = new EnvelopeAssembler();
        AssemblyResult last = null;
        foreach (var text in parts)
        {
            var part = ParseOrThrow(text);
            last = assembler.AddPart(part);
        }
        if (last == null || !last.Complete || last.Package == null)
            throw new InvalidOperationException("C# 编解码自检失败：组装未完成");
        if (last.Package.Kind != package.Kind || last.Package.Name != package.Name
            || !BytesEqual(last.Package.Payload, package.Payload))
            throw new InvalidOperationException("C# 编解码自检失败：组装字段或 payload 不一致");
    }

    // ---------------------------------------------------------------------
    // PARSE
    // ---------------------------------------------------------------------
    private static ParseFixture BuildParse(EncodeFixture encode)
    {
        var cases = new List<ParseCase>();
        var lookalikes = new List<LookalikeCase>();
        var byId = encode.Cases.ToDictionary(c => c.Id);
        var text = byId["enc.text.small-ascii"].Parts[0];

        void Accepted(string id, string description, string input, string compatibilityClass = null)
        {
            if (!EnvelopeCodec.TryParse(input, out var part, out var error))
                throw new InvalidOperationException($"设计为可解析，但 C# 拒绝：{id}：{error}");
            cases.Add(new ParseCase
            {
                Id = id, Description = description, Text = input, CompatibilityClass = compatibilityClass,
                Expect = new ParseExpect { Accepted = true, Part = ToView(part) },
            });
        }

        void Rejected(string id, string description, string input)
        {
            if (EnvelopeCodec.TryParse(input, out _, out var error))
                throw new InvalidOperationException($"设计为拒绝，但 C# 接受：{id}");
            cases.Add(new ParseCase
            {
                Id = id, Description = description, Text = input,
                Expect = new ParseExpect { Accepted = false, Error = error },
            });
        }

        foreach (var c in encode.Cases)
        {
            Accepted("parse.valid." + Suffix(c.Id), $"来自 {c.Id} 的第一块；完整字段值与类型应一致",
                c.Parts[0]);
        }
        Accepted("parse.valid.whitespace-around", "首尾空格/CR/LF/TAB 应被忽略", " \r\n\t" + text + "\r\n\t ");
        var withInternalWhitespace = string.Join("\n", Chunks(text, 37));
        Accepted("parse.valid.whitespace-inside", "字段/值内部的空白字符在解析前全部移除", withInternalWhitespace);
        Accepted("parse.valid.image-png-with-whitespace", "PNG 单块加首尾空白",
            "\r\n" + byId["enc.image.png-1x1"].Parts[0] + "  \n");
        Accepted("parse.valid.multi-part-2", "多块信封的第 2 块同样可解析", byId["enc.multi.two-parts-explicit-max"].Parts[1]);
        Accepted("parse.valid.data-noncanonical-tail", "D=AA：TryParse 只检查 base64url 字母表，不求值；C# 组装时才解码。严格 Rust 解码器可提前拒绝——记录为已知偏差",
            WithField(text, "D", "AA"), StrictRustHint);
        Accepted("parse.valid.data-length-mod4-one-deferred", "D=A：字母表合法但长度 %4==1；C# TryParse 接受，组装时才失败",
            WithField(text, "D", "A"), StrictRustHint);
        Accepted("parse.valid.name-noncanonical-tail", "NM=AB：C# 宽松解码得到含一个 NUL 的 1 字节名字；严格 Rust base64url 可拒绝——已知偏差",
            WithField(text, "NM", "AB"), StrictRustHint);

        Rejected("parse.invalid.null", "null 输入", null);
        Rejected("parse.invalid.empty", "空字符串", "");
        Rejected("parse.invalid.whitespace-only", "仅空白", " \r\n\t ");
        Rejected("parse.invalid.prefix-only", "只有前缀没有字段", Prefix);
        Rejected("parse.invalid.prefix-no-separator", "缺少前缀后的竖线", "@@XCB1");
        Rejected("parse.invalid.wrong-version", "协议版本 XCB2 不支持", "@@XCB2|" + Tail(text));
        Rejected("parse.invalid.lowercase-scheme", "小写 xcb1 前缀", "@@xcb1|" + Tail(text));
        Rejected("parse.invalid.wrong-sigil", "前缀 @XCB1 少一个 @", "@XCB1|" + Tail(text));
        Rejected("parse.invalid.leading-text", "前缀前有非空白文字", "说明：" + text);
        Rejected("parse.invalid.trailing-punctuation", "信封末尾有多余非空白字符", text + "。");
        Rejected("parse.invalid.trailing-separator", "末尾多余空字段 / 竖线", text + "|");

        foreach (var key in new[] { "ID", "P", "N", "T", "NM", "SM", "SZ", "Z", "D" })
        {
            Rejected("parse.invalid.missing-" + key.ToLowerInvariant(), $"缺少字段 {key}", WithoutField(text, key));
        }
        Rejected("parse.invalid.reorder-id-p", "字段顺序错误：ID 与 P 对调", FromTokens(Swap(Tokens(text), 0, 1)));
        Rejected("parse.invalid.reorder-d-before-z", "字段顺序错误：D 移到 Z 前", FromTokens(Swap(Tokens(text), 7, 8)));
        Rejected("parse.invalid.duplicate-d", "重复 D 字段", text + "|D=" + Field(text, "D"));
        Rejected("parse.invalid.duplicate-id", "首字段后重复 ID", FromTokens(InsertAfterFirst(Tokens(text), "ID=" + Field(text, "ID"))));
        Rejected("parse.invalid.extra-field", "在 D 前插入未知字段 X", FromTokens(InsertBeforeLast(Tokens(text), "X=1")));
        Rejected("parse.invalid.wrong-field-name", "D 改名为 E（缺 D + 多 E）", WithField(text, "D", Field(text, "D"), "E"));
        Rejected("parse.invalid.empty-field-token", "中间出现空字段（连续 ||）", text.Replace("|T=", "||T="));
        Rejected("parse.invalid.field-without-equals", "字段 O 缺少等号", FromTokens(Tokens(text).Select(t => t.StartsWith("T=") ? "T" : t)));
        Rejected("parse.invalid.key-without-equals", "字段名后没有 =value", FromTokens(Tokens(text).Select(t => t.StartsWith("T=") ? t.Substring(0, 1) : t)));

        Rejected("parse.invalid.id-uppercase", "ID 含大写十六进制（要求小写）", WithField(text, "ID", "A" + Field(text, "ID").Substring(1)));
        Rejected("parse.invalid.id-nonhex", "ID 含非十六进制 g", WithField(text, "ID", "g" + Field(text, "ID").Substring(1)));
        Rejected("parse.invalid.id-short", "ID 只有 15 位", WithField(text, "ID", Field(text, "ID").Substring(1)));
        Rejected("parse.invalid.id-long", "ID 有 17 位", WithField(text, "ID", Field(text, "ID") + "0"));
        Rejected("parse.invalid.id-empty", "ID 为空", WithField(text, "ID", ""));

        foreach (var (suffix, value) in new[]
        {
            ("zero", "0"), ("negative", "-1"), ("plus", "+1"), ("leading-zero", "01"),
            ("decimal", "1.0"), ("nonnumeric", "abc"), ("empty", ""), ("greater-than-n", "2"),
        })
            Rejected("parse.invalid.p-" + suffix, $"P={value} 非法（需规范十进制且 1<=P<=N）", WithField(text, "P", value));

        foreach (var (suffix, value) in new[]
        {
            ("zero", "0"), ("negative", "-1"), ("plus", "+1"), ("leading-zero", "01"),
            ("nonnumeric", "abc"), ("empty", ""), ("over-128", "129"),
            ("overflow-int", "999999999999999999999999999"),
        })
            Rejected("parse.invalid.n-" + suffix, $"N={value} 非法（需 1..128 的规范十进制）", WithField(text, "N", value));
        Rejected("parse.invalid.p-greater-than-n", "N=3、P=4", WithField(WithField(text, "N", "3"), "P", "4"));

        foreach (var value in new[] { "Q", "f", "FF", "" })
            Rejected("parse.invalid.t-" + (value.Length == 0 ? "empty" : value.ToLowerInvariant()),
                "T 只能是单个大写 F/I/T，实际为 " + value, WithField(text, "T", value));
        foreach (var value in new[] { "Q", "g", "", "G2", "N" })
            Rejected("parse.invalid.z-" + (value.Length == 0 ? "empty" : value.ToLowerInvariant()),
                "Z 只能是 G，实际为 " + value, WithField(text, "Z", value));

        Rejected("parse.invalid.base64url-bang", "D 含字母表外字符 !", WithField(text, "D", Field(text, "D") + "!"));
        Rejected("parse.invalid.base64url-plus", "D 使用标准 base64 的 +（必须 base64url）", WithField(text, "D", "+w"));
        Rejected("parse.invalid.base64url-slash", "D 使用标准 base64 的 /（必须 base64url）", WithField(text, "D", "/w"));
        Rejected("parse.invalid.base64url-padding", "D 含 = padding", WithField(text, "D", "AA=="));
        Rejected("parse.invalid.data-empty", "D 为空", WithField(text, "D", ""));

        Rejected("parse.invalid.sm-uppercase", "SM 含大写十六进制", WithField(text, "SM", "A" + Field(text, "SM").Substring(1)));
        Rejected("parse.invalid.sm-nonhex", "SM 含非十六进制 g", WithField(text, "SM", "g" + Field(text, "SM").Substring(1)));
        Rejected("parse.invalid.sm-short", "SM 只有 63 位", WithField(text, "SM", Field(text, "SM").Substring(1)));
        Rejected("parse.invalid.sm-long", "SM 有 65 位", WithField(text, "SM", Field(text, "SM") + "0"));
        Rejected("parse.invalid.sm-empty", "SM 为空", WithField(text, "SM", ""));

        foreach (var (suffix, value) in new[]
        {
            ("negative", "-1"), ("plus", "+1"), ("leading-zero", "05"), ("nonnumeric", "abc"), ("empty", ""),
            ("overflow-long", "9223372036854775808"), ("over-128mib", "134217729"),
        })
            Rejected("parse.invalid.sz-" + suffix, $"SZ={value} 非法（非负规范十进制且 <=134217728）", WithField(text, "SZ", value));

        Rejected("parse.invalid.name-bang", "NM 含字母表外字符 @", WithField(text, "NM", "@@@"));
        Rejected("parse.invalid.name-plus", "NM 使用标准 base64 的 +", WithField(text, "NM", "+w"));
        Rejected("parse.invalid.name-padding", "NM 含 = padding", WithField(text, "NM", "AA=="));
        Rejected("parse.invalid.name-mod4-one", "NM=A 长度 %4==1，无法解码", WithField(text, "NM", "A"));
        Rejected("parse.invalid.name-invalid-utf8", "NM=_w 解码为单字节 0xFF，非严格 UTF-8", WithField(text, "NM", "_w"));

        void Look(string id, string description, string input, bool expected)
        {
            var actual = EnvelopeCodec.LooksLikeEnvelope(input);
            if (actual != expected)
                throw new InvalidOperationException($"LooksLikeEnvelope 预期不符：{id}，实际 {actual}");
            lookalikes.Add(new LookalikeCase
            {
                Id = id, Description = description, Text = input, ExpectedLooksLikeEnvelope = expected,
            });
        }
        Look("lookalike.prefix-only", "只以 @@XCB1| 开头即返回 true；它是候选检测不是完整解析", Prefix, true);
        Look("lookalike.leading-whitespace-truncated", "Trim 后以前缀开头，即使内容截断也 true", "\r\n  @@XCB1|ID=not-finished", true);
        Look("lookalike.embedded", "前缀不在开头（前面有文字）", "日志：" + text, false);
        Look("lookalike.lowercase", "小写前缀", "@@xcb1|" + Tail(text), false);
        Look("lookalike.wrong-version", "@@XCB2 前缀", "@@XCB2|" + Tail(text), false);
        Look("lookalike.scheme-only", "只有 @@XCB1，无竖线", "@@XCB1", false);
        Look("lookalike.single-at", "只有 @XCB1 前缀", "@XCB1|" + Tail(text), false);
        Look("lookalike.empty", "空字符串", "", false);
        Look("lookalike.whitespace", "仅空白", " \t\r\n ", false);

        return new ParseFixture
        {
            Schema = ParseSchema,
            Description = "期望值来自旧 C# EnvelopeCodec.TryParse 的实际结果。error/message 文本仅用于定位，Rust 不要求逐字相同；accepted、part 字段值必须相同。CompatibilityClass 标记已记录的宽松/分层差异。",
            Provenance = MakeProvenance(),
            Cases = cases,
            LookalikeCases = lookalikes,
        };
    }

    // ---------------------------------------------------------------------
    // ASSEMBLE
    // ---------------------------------------------------------------------
    private static AssembleFixture BuildAssemble(EncodeFixture encode)
    {
        var cases = new List<AssembleCase>();
        var byId = encode.Cases.ToDictionary(c => c.Id);

        AssembleCase Simulate(string id, string description, IEnumerable<(string Label, string Text)> steps,
            string sourceEncodeId = null, string compatibilityClass = null, string compatibilityNote = null)
        {
            var assembler = new EnvelopeAssembler();
            var stepViews = new List<AssembleStep>();
            foreach (var (label, text) in steps)
            {
                var expect = new AssembleExpect();
                if (!EnvelopeCodec.TryParse(text, out var part, out var parseError))
                {
                    expect.ParseAccepted = false;
                    expect.ParseError = parseError;
                }
                else
                {
                    expect.ParseAccepted = true;
                    try
                    {
                        var result = assembler.AddPart(part);
                        expect.AddOutcome = "ok";
                        expect.Result = ToView(result);
                    }
                    catch (Exception ex)
                    {
                        expect.AddOutcome = "exception";
                        expect.ExceptionType = ex.GetType().Name;
                        expect.Message = ex.Message;
                    }
                }
                stepViews.Add(new AssembleStep { Label = label, Text = text, Expect = expect });
            }
            var c = new AssembleCase
            {
                Id = id, Description = description, SourceEncodeId = sourceEncodeId,
                CompatibilityClass = compatibilityClass, CompatibilityNote = compatibilityNote,
                Steps = stepViews, FinalSessionCount = assembler.SessionCount,
            };
            if (cases.Any(x => x.Id == id)) throw new InvalidOperationException("重复组装用例 ID：" + id);
            cases.Add(c);
            return c;
        }

        static IEnumerable<(string, string)> InOrder(IEnumerable<string> parts) =>
            parts.Select((p, i) => ($"index {i + 1}", p));

        // Every encoder output must assemble to the original package in C#.
        foreach (var c in encode.Cases)
        {
            var simulated = Simulate("assemble.valid." + Suffix(c.Id), $"按顺序组装 {c.Id} 的全部 {c.Parts.Count} 块",
                InOrder(c.Parts), c.Id);
            var last = simulated.Steps[^1].Expect;
            if (last.AddOutcome != "ok" || last.Result == null || !last.Result.Complete
                || last.Result.Package == null
                || last.Result.Package.PayloadBase64 != c.PayloadBase64
                || last.Result.Package.Kind != c.Kind || last.Result.Package.Name != c.Name)
                throw new InvalidOperationException("组装自检失败：" + simulated.Id);
            if (simulated.FinalSessionCount != 0)
                throw new InvalidOperationException("完成后应移除会话：" + simulated.Id);
        }

        var two = byId["enc.multi.two-parts-explicit-max"];
        var p1 = two.Parts[0];
        var p2 = two.Parts[1];
        var small = byId["enc.text.small-ascii"].Parts[0];

        Simulate("assemble.order.two-parts-reversed", "两块逆序到达（2→1），按 P 槽位重组后完成",
            new[] { ("index 2", p2), ("index 1", p1) }, two.Id);
        Simulate("assemble.duplicate.before-completion", "两块序列中重复第 1 块：DuplicatePart=true，ReceivedParts 不增",
            new[] { ("index 1 first", p1), ("index 1 duplicate", p1), ("index 2", p2) }, two.Id);
        Simulate("assemble.order.duplicate-out-of-order-completion", "先 2→2（重复）→1，乱序+重复容忍",
            new[] { ("index 2 first", p2), ("index 2 duplicate", p2), ("index 1", p1) }, two.Id);
        Simulate("assemble.duplicate.after-complete-restarts-session", "完成后会话已移除；再次收到同一块会新建未完成会话（应用层幂等另测）",
            new[] { ("index 1", p1), ("index 2 completes", p2), ("index 2 again", p2) }, two.Id);
        Simulate("assemble.duplicate.full-replay-completes-again", "完整重放两块：两次都完成，证明核心不做已接收去重",
            new[] { ("index 1", p1), ("index 2", p2), ("index 1 again", p1), ("index 2 again", p2) }, two.Id);
        Simulate("assemble.duplicate.single-replay-completes-again", "单块信封重发两次：每次都可独立完成（应用层负责幂等）",
            new[] { ("single first", small), ("single again", small) }, "enc.text.small-ascii");

        // Two independent IDs interleaved: completion is tracked per random ID.
        var packageA = PackageFromCase(two);
        var bParts = EnvelopeCodec.EncodeParts(packageA, two.ThresholdChars, two.MaxPayloadChars);
        if (bParts.Count != 2) throw new InvalidOperationException("交错会话的 B 组不是两块");
        if (ParseOrThrow(bParts[0]).Id == ParseOrThrow(p1).Id)
            throw new InvalidOperationException("随机 ID 冲突");
        Simulate("assemble.sessions.interleaved-two-ids",
            "两个不同 ID 的两块信封交错到达；各自独立累计，B 先完成，A 后完成",
            new[] { ("A index 1", p1), ("B index 2", bParts[1]), ("B index 1", bParts[0]),
                ("A index 2", p2) }, two.Id);

        var nParts = byId["enc.multi.n128-max"].Parts;
        if (nParts.Count != 128) throw new InvalidOperationException("N=128 基准不是 128 块");
        Simulate("assemble.n128.reversed", "N=128 最大块数、全部逆序到达，最后一块补齐后完成",
            nParts.Select((p, i) => ($"index {128 - i}", p)), "enc.multi.n128-max");

        // N=129 is accepted by TryParse? Record exactly what C# does.
        var n129 = WithField(WithField(small, "N", "129"), "P", "1");
        Simulate("assemble.limit.total-129", "N=129 超上限：记录 C# TryParse/AddPart 的实际拒绝层级",
            new[] { ("total=129", n129) }, "enc.text.small-ascii");

        var threePlus = byId["enc.threshold.minus-one"];
        if (threePlus.Parts.Count < 3) throw new InvalidOperationException("冲突用例至少需要 3 块");
        var a1 = threePlus.Parts[0];
        var a2 = threePlus.Parts[1];
        var a3 = threePlus.Parts[2];
        var conflictD = ToggleBase64Char(ParseOrThrow(a1).Data);
        var sameSlotConflict = WithField(a1, "D", conflictD);
        if (sameSlotConflict == a1) throw new InvalidOperationException("同槽冲突数据未变化");
        var conflictSim = Simulate("assemble.conflict.same-slot-different-data",
            "未完成会话中同 P 槽不同 D：抛错并清除该 ID 会话；之后合法块可作为新会话开始",
            new[] { ("index 1", a1), ("index 2", a2), ("index 1 with other D", sameSlotConflict),
                ("index 2 after reset", a2) }, threePlus.Id);
        RequireException(conflictSim, 2);
        if (conflictSim.FinalSessionCount != 1) throw new InvalidOperationException("同槽冲突后重建会话计数应为 1");

        // Metadata conflicts against an existing valid, incomplete session.
        var basePart = ParseOrThrow(a2);
        var mismatches = new (string Suffix, string Label, string MutatedPart)[]
        {
            ("kind", "T=F 改为 T=I", WithField(a2, "T", "I")),
            ("total", "N 增 1（仍满足 P<=N 且 <=128）", WithField(a2, "N", (basePart.Total + 1).ToString())),
            ("name", "NM 改为另一个合法 UTF-8 名字", WithField(a2, "NM", Base64Url(Utf8.GetBytes(threePlus.Name + "（另一份）")))),
            ("payload-hash", "SM 改为另一个合法 SHA-256（全 0）", WithField(a2, "SM", new string('0', 64))),
            ("original-size", "SZ 增 1", WithField(a2, "SZ", (threePlus.PayloadLength + 1).ToString())),
        };
        foreach (var m in mismatches)
        {
            var c = Simulate("assemble.conflict." + m.Suffix, "已有会话元数据冲突：" + m.Label + "；抛错并清除该会话",
                new[] { ("index 1 establishes metadata", a1), (m.Label, m.MutatedPart) }, threePlus.Id);
            RequireException(c, 1);
            if (c.FinalSessionCount != 0) throw new InvalidOperationException("元数据冲突后会话应清除：" + m.Suffix);
        }

        // Malformed payloads: TryParse accepts field shapes; finalization throws.
        string SingleData(EncodeCase source, string data) =>
            WithField(WithField(source.Parts[0], "N", "1"), "D", data);

        var badBase64 = Simulate("assemble.data.base64-length-mod4-one",
            "单块 D=A（TryParse 通过；合计长度 %4==1 → AddPart 解码失败）",
            new[] { ("bad D", SingleData(byId["enc.text.small-ascii"], "A")) }, "enc.text.small-ascii");
        RequireException(badBase64, 0);
        if (badBase64.FinalSessionCount != 0) throw new InvalidOperationException("失败的单块不应留会话");

        var badGzipText = Base64Url(Utf8.GetBytes("this is not a gzip stream"));
        var badGzip = Simulate("assemble.data.gzip-invalid",
            "D 为合法 base64url 但不是 gzip（TryParse 通过；AddPart 解压失败）",
            new[] { ("not gzip", SingleData(byId["enc.text.small-ascii"], badGzipText)) }, "enc.text.small-ascii");
        RequireException(badGzip, 0);
        if (badGzip.FinalSessionCount != 0) throw new InvalidOperationException("gzip 失败不应留会话");

        var validGzipBytes = DecodeBase64Url(ParseOrThrow(byId["enc.text.small-ascii"].Parts[0]).Data);
        var truncated = Base64Url(validGzipBytes[..^4]);
        var truncatedCase = Simulate("assemble.data.gzip-truncated-trailer",
            "合法 gzip 截掉末尾 4 字节（只剩 CRC、缺 ISIZE）。实测 .NET GZipStream 仍成功；严格 Rust gzip 可拒绝，标记为已知偏差。",
            new[] { ("truncated gzip", SingleData(byId["enc.text.small-ascii"], truncated)) }, "enc.text.small-ascii");
        var truncatedAccepted = truncatedCase.Steps[0].Expect.AddOutcome == "ok"
            && truncatedCase.Steps[0].Expect.Result.Complete
            && truncatedCase.Steps[0].Expect.Result.Package.PayloadBase64 == byId["enc.text.small-ascii"].PayloadBase64;
        if (truncatedAccepted)
        {
            truncatedCase.CompatibilityClass = StrictRustHint;
            truncatedCase.CompatibilityNote = "旧 C# 的 GZipStream 在缺少最后 4 字节 ISIZE 时仍返回完整 payload；严格 Rust gzip 实现可拒绝并记为已知偏差。";
        }
        else
        {
            RequireException(truncatedCase, 0);
        }

        var corruptBytes = validGzipBytes.ToArray();
        corruptBytes[corruptBytes.Length / 2] ^= 0xFF;
        var corruptCase = Simulate("assemble.data.gzip-corrupt-body",
            "翻转合法 gzip 压缩体中段的一个字节（TryParse 通过；AddPart 解压或校验失败）",
            new[] { ("corrupt gzip body", SingleData(byId["enc.text.small-ascii"], Base64Url(corruptBytes))) }, "enc.text.small-ascii");
        RequireException(corruptCase, 0);

        var random4k = byId["enc.files.random-4k-single"];
        var tooSmall = Simulate("assemble.data.zipbomb-declared-smaller",
            "D 正常解压为 4096 B，但 SZ 声明 2048：解压累计超声明即停止（仅 4 KiB 安全样本，不是真炸弹）",
            new[] { ("declared 2048", WithField(random4k.Parts[0], "SZ", "2048")) }, random4k.Id);
        RequireException(tooSmall, 0);

        var tooLarge = Simulate("assemble.data.size-exceeds-declared",
            "D 正常解压为 4096 B，但 SZ 声明 4196：解压后大小与声明不一致（偏小方向）",
            new[] { ("declared 4196", WithField(random4k.Parts[0], "SZ", (random4k.PayloadLength + 100).ToString())) }, random4k.Id);
        RequireException(tooLarge, 0);

        var wrongHash = Simulate("assemble.data.sha256-mismatch",
            "gzip/大小正常但 SM 与解压内容不符：解压完成后 SHA-256 校验失败",
            new[] { ("wrong SHA", WithField(random4k.Parts[0], "SM", new string('0', 64))) }, random4k.Id);
        RequireException(wrongHash, 0);

        var multiBad = Simulate("assemble.data.multipart-total-mod4-one",
            "两块各自字母表合法（D=AA 与 D=AAA），拼接后总长 5（%4==1）才在补齐时解码失败；会话清除",
            new[] { ("index 1 D=AA", WithField(p1, "D", "AA")), ("index 2 D=AAA", WithField(p2, "D", "AAA")) }, two.Id);
        RequireException(multiBad, 1);
        if (multiBad.FinalSessionCount != 0) throw new InvalidOperationException("多块 malformed base64 失败应移除会话");

        // Known intentional strictness differences. Only claim a difference
        // after probing the old implementation itself.
        EncodeCase noncanonicalSource = null;
        EnvelopePart noncanonicalOriginal = null;
        string noncanonicalD = null;
        foreach (var candidate in encode.Cases.Where(x => x.Parts.Count == 1))
        {
            var original = ParseOrThrow(candidate.Parts[0]);
            var variant = TryMakeNoncanonicalTail(original.Data);
            if (variant != null)
            {
                noncanonicalSource = candidate;
                noncanonicalOriginal = original;
                noncanonicalD = variant;
                break;
            }
        }
        if (noncanonicalSource == null) throw new InvalidOperationException("找不到可用于非规范尾比特的 base64url D");
        var noncanonicalPart = WithField(WithField(noncanonicalSource.Parts[0], "N", "1"), "D", noncanonicalD);
        var noncanonicalSim = Simulate("assemble.data.base64-noncanonical-tail-bits",
            "D 仅改动最后一个 base64url 字符的未使用低位比特，解码字节相同；C# 忽略尾比特所以成功。严格 Rust 解码器可拒绝并记为已知偏差。",
            new[] { ("noncanonical D tail bits", noncanonicalPart) }, noncanonicalSource.Id,
            StrictRustHint, "C# DecodeBase64Url 忽略未使用尾比特；协议推荐规范编码。兼容用例不要求 Rust 接受。");
        if (noncanonicalSim.Steps[0].Expect.AddOutcome != "ok"
            || !noncanonicalSim.Steps[0].Expect.Result.Complete
            || noncanonicalSim.Steps[0].Expect.Result.Package.PayloadBase64 != noncanonicalSource.PayloadBase64)
            throw new InvalidOperationException("C# 未接受非规范尾比特探测，请重新分类该差异");

        var trailingBytes = validGzipBytes.Concat(new byte[] { 0xDE, 0xAD, 0xBE, 0xEF }).ToArray();
        var trailingD = Base64Url(trailingBytes);
        var trailingPart = SingleData(byId["enc.text.small-ascii"], trailingD);
        var trailingSim = Simulate("assemble.data.gzip-trailing-bytes",
            "合法 gzip 后附加 4 个垃圾字节。记录 .NET GZipStream 是否忽略 tail；若 C# 接受而 Rust 严格拒绝，标记为已知偏差。",
            new[] { ("gzip + trailing bytes", trailingPart) }, "enc.text.small-ascii");
        var trailingAccepted = trailingSim.Steps[0].Expect.AddOutcome == "ok"
            && trailingSim.Steps[0].Expect.Result.Complete
            && trailingSim.Steps[0].Expect.Result.Package.PayloadBase64 == byId["enc.text.small-ascii"].PayloadBase64;
        if (trailingAccepted)
        {
            trailingSim.CompatibilityClass = StrictRustHint;
            trailingSim.CompatibilityNote = "旧 C# 的 GZipStream 解压首个成员后忽略尾随 4 字节；Rust 严格 gzip 实现可拒绝并记为已知偏差。";
        }

        return new AssembleFixture
        {
            Schema = AssembleSchema,
            Description = "期望值来自旧 C# EnvelopeAssembler 实际执行。addOutcome=ok 时比较 id/complete/duplicatePart/receivedParts/totalParts/package；addOutcome=exception 时只要求抛错（exceptionType/message 供定位，非跨语言逐字契约）；parseAccepted=false 时无需调用 AddPart。finalSessionCount 为该序列结束时 C# SessionCount。",
            Provenance = MakeProvenance(),
            Cases = cases,
        };
    }

    private static void RequireException(AssembleCase c, int stepIndex)
    {
        var e = c.Steps[stepIndex].Expect;
        if (e.AddOutcome != "exception")
            throw new InvalidOperationException($"{c.Id} 第 {stepIndex + 1} 步设计为异常，但 C# 结果为 {e.AddOutcome}");
    }

    // ---------------------------------------------------------------------
    // VIEWS / PROTOCOL HELPERS
    // ---------------------------------------------------------------------
    public static ParsedPartView ToView(EnvelopePart p) => new()
    {
        Id = p.Id, PartIndex = p.Index, PartTotal = p.Total, Kind = KindChar(p.Kind).ToString(),
        Name = p.Name, NameBytes = p.Name == null ? null : Utf8.GetByteCount(p.Name),
        PayloadHash = p.PayloadHash, OriginalSize = p.OriginalSize, Data = p.Data,
    };

    public static AssemblyResultView ToView(AssemblyResult r) => new()
    {
        Id = r.Id, Complete = r.Complete, DuplicatePart = r.DuplicatePart,
        ReceivedParts = r.ReceivedParts, TotalParts = r.TotalParts, Package = ToView(r.Package),
    };

    private static PackageView ToView(TransferPackage p) => p == null ? null : new PackageView
    {
        Kind = KindChar(p.Kind).ToString(), Name = p.Name, PayloadSha256 = Sha256Hex(p.Payload),
        PayloadBase64 = Convert.ToBase64String(p.Payload), PayloadLength = p.Payload.Length,
    };

    public static TransferPackage PackageFromCase(EncodeCase c) => new()
    {
        Kind = KindFromChar(c.Kind), Name = c.Name, Payload = Convert.FromBase64String(c.PayloadBase64),
    };

    private static TransferPackage Package(TransferKind kind, string name, byte[] payload) =>
        new() { Kind = kind, Name = name, Payload = payload };

    private static (string Raw, EnvelopePart Part) EncodeAndInspect(TransferPackage package)
    {
        var parts = EnvelopeCodec.EncodeParts(package, 0, 0);
        if (parts == null || parts.Count != 1) throw new InvalidOperationException("EncodeParts(0,0) 应返回恰好一块");
        return (parts[0], ParseOrThrow(parts[0]));
    }

    private static EnvelopePart ParseOrThrow(string text)
    {
        if (!EnvelopeCodec.TryParse(text, out var part, out var error))
            throw new InvalidOperationException("C# TryParse 意外失败：" + error);
        return part;
    }

    private static char KindChar(TransferKind kind) => kind switch
    {
        TransferKind.Files => 'F', TransferKind.Image => 'I', TransferKind.Text => 'T',
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    private static TransferKind KindFromChar(string kind) => kind switch
    {
        "F" => TransferKind.Files, "I" => TransferKind.Image, "T" => TransferKind.Text,
        _ => throw new ArgumentException("kind 必须是 F/I/T：" + kind),
    };

    private static string Suffix(string id) => id.StartsWith("enc.", StringComparison.Ordinal) ? id[4..] : id;
    private static bool BytesEqual(byte[] a, byte[] b) => a.AsSpan().SequenceEqual(b);
    private static string Sha256Hex(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] DecodeBase64Url(string s)
    {
        if (s.Length % 4 == 1) throw new FormatException("base64url length %4 == 1");
        var std = s.Replace('-', '+').Replace('_', '/');
        std += new string('=', (4 - std.Length % 4) % 4);
        return Convert.FromBase64String(std);
    }

    private static string TryMakeNoncanonicalTail(string d)
    {
        var rem = d.Length % 4;
        if (rem == 0) return null;
        var unusedBits = rem == 2 ? 4 : 2; // rem==3 is legal; rem==1 never decodable
        if (rem != 2 && rem != 3) return null;
        var mask = (1 << unusedBits) - 1;
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";
        var value = alphabet.IndexOf(d[^1]);
        if (value < 0 || (value & mask) != 0) return null;
        var changed = value + 1; // flips only an unused low bit, decoded bytes stay the same
        if ((changed & ~mask & 0x3F & ~mask) != (value & ~mask & 0x3F & ~mask)) return null;
        return d[..^1] + alphabet[changed];
    }

    private static string ToggleBase64Char(string data)
    {
        if (string.IsNullOrEmpty(data)) throw new InvalidOperationException("不能变异空的 D");
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";
        var old = alphabet.IndexOf(data[0]);
        return alphabet[(old + 1) % 64] + data[1..];
    }

    private static byte[] DeterministicBytes(string seed, int length)
    {
        var result = new byte[length];
        var offset = 0;
        var counter = 0;
        while (offset < length)
        {
            var block = SHA256.HashData(Utf8.GetBytes($"clipboard-bridge-golden:{seed}:{counter++}"));
            var take = Math.Min(block.Length, length - offset);
            Buffer.BlockCopy(block, 0, result, offset, take);
            offset += take;
        }
        return result;
    }

    private static IEnumerable<string> Chunks(string value, int size)
    {
        for (var i = 0; i < value.Length; i += size)
            yield return value.Substring(i, Math.Min(size, value.Length - i));
    }

    private static string Tail(string text) => text.StartsWith(Prefix, StringComparison.Ordinal) ? text[Prefix.Length..] : text;
    private static string FromTokens(IEnumerable<string> tokens) => Prefix + string.Join("|", tokens);
    private static List<string> Tokens(string text) => Tail(text).Split('|').ToList();

    private static string Field(string text, string key)
    {
        var token = Tokens(text).SingleOrDefault(t => t.StartsWith(key + "=", StringComparison.Ordinal));
        if (token == null) throw new InvalidOperationException($"字段 {key} 不存在");
        return token[(key.Length + 1)..];
    }

    private static string WithField(string text, string key, string value, string newKey = null)
    {
        var tokens = Tokens(text);
        var idx = tokens.FindIndex(t => t.StartsWith(key + "=", StringComparison.Ordinal));
        if (idx < 0) throw new InvalidOperationException($"字段 {key} 不存在");
        tokens[idx] = (newKey ?? key) + "=" + value;
        return FromTokens(tokens);
    }

    private static string WithoutField(string text, string key) =>
        FromTokens(Tokens(text).Where(t => !t.StartsWith(key + "=", StringComparison.Ordinal)));

    private static List<string> Swap(List<string> tokens, int a, int b)
    {
        var copy = tokens.ToList();
        (copy[a], copy[b]) = (copy[b], copy[a]);
        return copy;
    }

    private static List<string> InsertAfterFirst(List<string> tokens, string value)
    {
        var copy = tokens.ToList();
        copy.Insert(1, value);
        return copy;
    }

    private static List<string> InsertBeforeLast(List<string> tokens, string value)
    {
        var copy = tokens.ToList();
        copy.Insert(copy.Count - 1, value);
        return copy;
    }
}
