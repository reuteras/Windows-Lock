using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using PeerLink;
using Xunit;

namespace PeerLink.Tests;

/// <summary>
/// Build provenance checks on the real attestations of release v0.3.1 (GitHub's answer for the
/// x64 exe, with the expiring bundle download links removed): see tests/vectors/provenance.
/// </summary>
public sealed class ProvenanceTests
{
    private const string X64 = "Windows-Lock-0.3.1-win-x64.exe";
    private const string X64Sha256 = "512803c7f4cac02352b44688017ea76f2ca218409db29f54ef5a2fac776405b6";
    private const string Arm64 = "Windows-Lock-0.3.1-win-arm64.exe";
    private const string Arm64Sha256 = "60a4d7ab38c704860982975b348ea40742c59bafbb44e997199f1cf5d966124b";
    private const string SlsaProvenance = "https://slsa.dev/provenance/v1";

    private static readonly string Answer =
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "provenance", "v0.3.1-win-x64.json"));

    private static (bool Ok, string Error) Verify(string answer, string name = X64, string sha256 = X64Sha256)
    {
        var ok = Provenance.TryVerify(Encoding.UTF8.GetBytes(answer), name, sha256, out var error);
        return (ok, error);
    }

    /// <summary>The answer with the SLSA provenance bundle changed by <paramref name="change"/>.</summary>
    private static string WithProvenance(Action<JsonObject> change)
    {
        var root = JsonNode.Parse(Answer)!.AsObject();
        foreach (var attestation in root["attestations"]!.AsArray())
        {
            var bundle = attestation!["bundle"]!.AsObject();
            var statement = JsonNode.Parse(Convert.FromBase64String(bundle["dsseEnvelope"]!["payload"]!.GetValue<string>()))!;
            if (statement["predicateType"]!.GetValue<string>() == SlsaProvenance)
            {
                change(bundle);
            }
        }
        return root.ToJsonString();
    }

    private static JsonObject TlogEntry(JsonObject bundle) =>
        bundle["verificationMaterial"]!["tlogEntries"]![0]!.AsObject();

    /// <summary>Changes the in-toto statement and puts it back, leaving the signature as it was.</summary>
    private static void EditStatement(JsonObject bundle, Action<JsonNode> change)
    {
        var envelope = bundle["dsseEnvelope"]!;
        var statement = JsonNode.Parse(Convert.FromBase64String(envelope["payload"]!.GetValue<string>()))!;
        change(statement);
        envelope["payload"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(statement.ToJsonString()));
    }

    [Fact]
    public void AcceptsTheReleaseWorkflowsProvenance()
    {
        var (ok, error) = Verify(Answer);
        Assert.True(ok, error);
        // The same attestation lists both exes.
        Assert.True(Verify(Answer, Arm64, Arm64Sha256).Ok);
        Assert.True(Verify(Answer, X64, X64Sha256.ToUpperInvariant()).Ok);
    }

    [Fact]
    public void AttestationsUrlIsThisRepositorysOnGitHub()
    {
        Assert.Equal(
            new Uri($"https://api.github.com/repos/reuteras/Windows-Lock/attestations/sha256:{X64Sha256}"),
            Provenance.AttestationsUrl(X64Sha256));
    }

    [Fact]
    public void RejectsAnotherFile()
    {
        Assert.False(Verify(Answer, X64, Arm64Sha256).Ok);
        Assert.False(Verify(Answer, Arm64, X64Sha256).Ok);
        Assert.False(Verify(Answer, X64, new string('0', 64)).Ok);
        Assert.False(Verify(Answer, "Windows-Lock-0.3.2-win-x64.exe", X64Sha256).Ok);
    }

    [Fact]
    public void RejectsAnotherRepository()
    {
        var other = new Provenance.Identity("1", "https://github.com/someone/Windows-Lock", ".github/workflows/release.yml");
        Assert.False(Provenance.TryVerify(Encoding.UTF8.GetBytes(Answer), X64, X64Sha256, other, out var error));
        Assert.Contains("not this repository's release workflow", error, StringComparison.Ordinal);

        var sameUrlOtherId = Provenance.Expected with { RepositoryId = "42" };
        Assert.False(Provenance.TryVerify(Encoding.UTF8.GetBytes(Answer), X64, X64Sha256, sameUrlOtherId, out error));
        Assert.Contains("does not name this repository", error, StringComparison.Ordinal);

        var otherWorkflow = Provenance.Expected with { WorkflowPath = ".github/workflows/build.yml" };
        Assert.False(Provenance.TryVerify(Encoding.UTF8.GetBytes(Answer), X64, X64Sha256, otherWorkflow, out _));
    }

    [Fact]
    public void RejectsAChangedStatement()
    {
        // Point the x64 entry at another file: the signed and logged statement no longer matches.
        var answer = WithProvenance(bundle => EditStatement(bundle, statement =>
        {
            foreach (var subject in statement["subject"]!.AsArray())
            {
                if (subject!["name"]!.GetValue<string>() == X64)
                {
                    subject["digest"]!["sha256"] = new string('0', 64);
                }
            }
        }));
        var (ok, error) = Verify(answer, X64, new string('0', 64));
        Assert.False(ok);
        Assert.Contains("transparency log entry is for another statement", error, StringComparison.Ordinal);
    }

    [Fact]
    public void RejectsAChangedSignature()
    {
        var answer = WithProvenance(bundle =>
        {
            var signature = bundle["dsseEnvelope"]!["signatures"]![0]!;
            var bytes = Convert.FromBase64String(signature["sig"]!.GetValue<string>());
            bytes[^1] ^= 1;
            signature["sig"] = Convert.ToBase64String(bytes);
        });
        Assert.False(Verify(answer).Ok);
    }

    [Fact]
    public void RejectsAChangedLogTime()
    {
        var answer = WithProvenance(bundle =>
        {
            var entry = TlogEntry(bundle);
            entry["integratedTime"] = (long.Parse(entry["integratedTime"]!.GetValue<string>(), CultureInfo.InvariantCulture) + 1).ToString(CultureInfo.InvariantCulture);
        });
        var (ok, error) = Verify(answer);
        Assert.False(ok);
        Assert.Contains("transparency log's promise is not valid", error, StringComparison.Ordinal);
    }

    [Fact]
    public void RejectsAnEntryFromAnotherLog()
    {
        var answer = WithProvenance(bundle =>
            TlogEntry(bundle)["logId"]!["keyId"] = Convert.ToBase64String(new byte[32]));
        Assert.False(Verify(answer).Ok);
    }

    [Fact]
    public void RejectsABundleWithoutLogEntry()
    {
        var answer = WithProvenance(bundle => bundle["verificationMaterial"]!.AsObject().Remove("tlogEntries"));
        var (ok, error) = Verify(answer);
        Assert.False(ok);
        Assert.Contains("not in the transparency log", error, StringComparison.Ordinal);
    }

    [Fact]
    public void RejectsAnotherCertificate()
    {
        // GitHub's own release attestation certificate is not from Fulcio, nor in the log entry.
        var root = JsonNode.Parse(Answer)!.AsObject();
        var attestations = root["attestations"]!.AsArray();
        string? githubCertificate = null;
        foreach (var attestation in attestations)
        {
            var material = attestation!["bundle"]!["verificationMaterial"]!;
            if (material["tlogEntries"] is null)
            {
                githubCertificate = material["certificate"]!["rawBytes"]!.GetValue<string>();
            }
        }
        Assert.NotNull(githubCertificate);
        var answer = WithProvenance(bundle =>
            bundle["verificationMaterial"]!["certificate"]!["rawBytes"] = githubCertificate);
        Assert.False(Verify(answer).Ok);
    }

    [Fact]
    public void GitHubsReleaseAttestationAloneIsNotEnough()
    {
        var root = JsonNode.Parse(Answer)!.AsObject();
        var attestations = root["attestations"]!.AsArray();
        for (var index = attestations.Count - 1; index >= 0; index--)
        {
            if (attestations[index]!["bundle"]!["verificationMaterial"]!["tlogEntries"] is not null)
            {
                attestations.RemoveAt(index);
            }
        }
        Assert.Single(attestations);
        var (ok, error) = Verify(root.ToJsonString());
        Assert.False(ok);
        Assert.Equal("no build provenance attestation from the release workflow", error);
    }

    [Theory]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("{\"attestations\":[]}")]
    [InlineData("{\"attestations\":[{\"bundle\":{}}]}")]
    [InlineData("{\"attestations\":[{\"bundle\":{\"dsseEnvelope\":{\"payloadType\":\"application/vnd.in-toto+json\",\"payload\":\"!\"}}}]}")]
    public void RejectsMalformedAnswers(string answer)
    {
        Assert.False(Verify(answer).Ok);
    }

    [Fact]
    public void PreAuthenticationEncodingIsDsseV1()
    {
        var encoded = Provenance.PreAuthenticationEncoding("http://example.com/HelloWorld", "hello world"u8.ToArray());
        Assert.Equal("DSSEv1 29 http://example.com/HelloWorld 11 hello world", Encoding.UTF8.GetString(encoded));
    }
}
