using System.Text.Json;
using System.Text.Json.Serialization;

namespace ClipboardBridge.Golden;

// These DTOs are the public schema. They deliberately store protocol VALUES
// (strings, numbers, decoded payload bytes) rather than an entire opaque
// envelope where the ID is random.
public sealed class Provenance
{
    public string Generator { get; set; }
    public string SourceCommit { get; set; }
    public string Runtime { get; set; }
    public string Os { get; set; }
    public string GeneratedAtUtc { get; set; }
    public List<SourceFileHash> SourceFiles { get; set; }
}

public sealed class SourceFileHash
{
    public string Path { get; set; }
    public string Sha256 { get; set; }
}

public sealed class EncodeFixture
{
    public string Schema { get; set; }
    public string Description { get; set; }
    public Provenance Provenance { get; set; }
    public List<EncodeCase> Cases { get; set; }
}

public sealed class EncodeCase
{
    public string Id { get; set; }
    public string Description { get; set; }
    public string Kind { get; set; }
    public string Name { get; set; }
    public string PayloadBase64 { get; set; }
    public string PayloadSha256 { get; set; }
    public int PayloadLength { get; set; }
    public int ThresholdChars { get; set; }
    public int MaxPayloadChars { get; set; }
    public int EncodedDataChars { get; set; }
    public int? SingleEnvelopeChars { get; set; }
    public string ExpectedAssembledPayloadSha256 { get; set; }
    public List<string> Parts { get; set; }
}

public sealed class ParseFixture
{
    public string Schema { get; set; }
    public string Description { get; set; }
    public Provenance Provenance { get; set; }
    public List<ParseCase> Cases { get; set; }
    public List<LookalikeCase> LookalikeCases { get; set; }
}

public sealed class ParseCase
{
    public string Id { get; set; }
    public string Description { get; set; }
    public string CompatibilityClass { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string Text { get; set; }
    public ParseExpect Expect { get; set; }
}

public sealed class ParseExpect
{
    public bool Accepted { get; set; }
    public ParsedPartView Part { get; set; }
    public string Error { get; set; }
}

public sealed class ParsedPartView
{
    public string Id { get; set; }
    public int PartIndex { get; set; }
    public int PartTotal { get; set; }
    public string Kind { get; set; }
    public string Name { get; set; }
    public int? NameBytes { get; set; }
    public string PayloadHash { get; set; }
    public long OriginalSize { get; set; }
    public string Data { get; set; }
}

public sealed class LookalikeCase
{
    public string Id { get; set; }
    public string Description { get; set; }
    public string Text { get; set; }
    public bool ExpectedLooksLikeEnvelope { get; set; }
}

public sealed class AssembleFixture
{
    public string Schema { get; set; }
    public string Description { get; set; }
    public Provenance Provenance { get; set; }
    public List<AssembleCase> Cases { get; set; }
}

public sealed class AssembleCase
{
    public string Id { get; set; }
    public string Description { get; set; }
    public string SourceEncodeId { get; set; }
    public string CompatibilityClass { get; set; }
    public string CompatibilityNote { get; set; }
    public List<AssembleStep> Steps { get; set; }
    public int FinalSessionCount { get; set; }
}

public sealed class AssembleStep
{
    public string Label { get; set; }
    public string Text { get; set; }
    public AssembleExpect Expect { get; set; }
}

public sealed class AssembleExpect
{
    public bool ParseAccepted { get; set; }
    public string ParseError { get; set; }
    public string AddOutcome { get; set; }
    public AssemblyResultView Result { get; set; }
    public string ExceptionType { get; set; }
    public string Message { get; set; }
}

public sealed class AssemblyResultView
{
    public string Id { get; set; }
    public bool Complete { get; set; }
    public bool DuplicatePart { get; set; }
    public int ReceivedParts { get; set; }
    public int TotalParts { get; set; }
    public PackageView Package { get; set; }
}

public sealed class PackageView
{
    public string Kind { get; set; }
    public string Name { get; set; }
    public string PayloadSha256 { get; set; }
    public string PayloadBase64 { get; set; }
    public int PayloadLength { get; set; }
}

public sealed class ManifestFile
{
    public string Name { get; set; }
    public string SchemaVersion { get; set; }
    public int Cases { get; set; }
    public int Bytes { get; set; }
    public string Sha256 { get; set; }
}

public sealed class Manifest
{
    public string Schema { get; set; }
    public string Generator { get; set; }
    public string SourceCommit { get; set; }
    public string Runtime { get; set; }
    public string GeneratedAtUtc { get; set; }
    public List<ManifestFile> Files { get; set; }
    public Dictionary<string, int> Counts { get; set; }
    public List<string> CompatibilityNotes { get; set; }
    public List<string> CoverageNotes { get; set; }
}

public sealed class GoldenOptions
{
    [JsonIgnore]
    public JsonSerializerOptions Json { get; } = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
}
