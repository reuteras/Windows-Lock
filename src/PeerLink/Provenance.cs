using System.Formats.Asn1;
using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

namespace PeerLink;

/// <summary>
/// Checks that a release file was built by this repository's release workflow, from the build
/// provenance attestation that <c>actions/attest-build-provenance</c> creates for every release.
/// </summary>
/// <remarks>
/// The attestation is a Sigstore bundle: an in-toto statement (SLSA provenance) that names the
/// file by SHA-256, signed in a DSSE envelope with a short-lived certificate from Sigstore's
/// Fulcio CA. Fulcio writes the workflow's identity into the certificate, and Sigstore's Rekor
/// transparency log records the signature and promises, with its own signature, when it did.
/// A file passes only if all of this holds:
/// <list type="number">
/// <item>Rekor's promise (signed entry timestamp) verifies with the pinned Rekor key, and the log
/// entry is for exactly this payload, signature and certificate.</item>
/// <item>The certificate chains to the pinned Fulcio root, at the time Rekor logged it, and is for
/// code signing.</item>
/// <item>The certificate names this repository (by ID and URL), the release workflow on
/// <c>main</c> or a <c>v*</c> tag, GitHub's OIDC issuer and a GitHub-hosted runner.</item>
/// <item>The DSSE signature over the statement verifies with the certificate's key.</item>
/// <item>The statement is SLSA provenance from that workflow and lists the file's name and SHA-256.</item>
/// </list>
/// Only .NET's built-in cryptography is used. The trust material is Sigstore's public-good
/// instance (github.com/sigstore/root-signing, targets/trusted_root.json): if Sigstore rotates the
/// Fulcio CA or the Rekor key, or GitHub's bundles stop carrying a signed entry timestamp (Rekor v2),
/// verification fails and the update is not installed until a release with new trust material is
/// installed by hand.
/// </remarks>
public static class Provenance
{
    /// <summary>GitHub's attestations for a SHA-256 digest; public repositories need no token.</summary>
    public static Uri AttestationsUrl(string sha256) =>
        new($"https://api.github.com/repos/{UpdateCheck.Repository}/attestations/sha256:{sha256}");

    /// <summary>Who may have built a release: this repository's release workflow.</summary>
    internal sealed record Identity(string RepositoryId, string RepositoryUrl, string WorkflowPath);

    internal static readonly Identity Expected = new(
        RepositoryId: "1499337243",
        RepositoryUrl: "https://github.com/" + UpdateCheck.Repository,
        WorkflowPath: ".github/workflows/release.yml");

    private const string OidcIssuer = "https://token.actions.githubusercontent.com";
    private const string InTotoPayloadType = "application/vnd.in-toto+json";
    private const string StatementType = "https://in-toto.io/Statement/v1";
    private const string SlsaProvenance = "https://slsa.dev/provenance/v1";
    private const string CodeSigningEku = "1.3.6.1.5.5.7.3.3";

    // Fulcio certificate extensions (OID 1.3.6.1.4.1.57264.1.x), DER-encoded UTF8String values.
    private const string ExtIssuer = "1.3.6.1.4.1.57264.1.8";
    private const string ExtBuildSignerUri = "1.3.6.1.4.1.57264.1.9";
    private const string ExtRunnerEnvironment = "1.3.6.1.4.1.57264.1.11";
    private const string ExtSourceRepositoryUri = "1.3.6.1.4.1.57264.1.12";
    private const string ExtSourceRepositoryRef = "1.3.6.1.4.1.57264.1.14";
    private const string ExtSourceRepositoryId = "1.3.6.1.4.1.57264.1.15";

    // Sigstore public-good trust root (trusted_root.json): Fulcio root and intermediate (valid
    // 2022-04-13 to 2031-10-05) and the Rekor log key, ECDSA P-256 (log ID is its SHA-256).
    private const string FulcioRoot =
        "MIIB9zCCAXygAwIBAgIUALZNAPFdxHPwjeDloDwyYChAO/4wCgYIKoZIzj0EAwMwKjEVMBMGA1UEChMMc2lnc3RvcmUuZGV2MREwDwYDVQQDEwhzaWdzdG9yZTAe"
        + "Fw0yMTEwMDcxMzU2NTlaFw0zMTEwMDUxMzU2NThaMCoxFTATBgNVBAoTDHNpZ3N0b3JlLmRldjERMA8GA1UEAxMIc2lnc3RvcmUwdjAQBgcqhkjOPQIBBgUrgQQA"
        + "IgNiAAT7XeFT4rb3PQGwS4IajtLk3/OlnpgangaBclYpsYBr5i+4ynB07ceb3LP0OIOZdxexX69c5iVuyJRQ+Hz05yi+UF3uBWAlHpiS5sh0+H2GHE7SXrk1EC5m"
        + "1Tr19L9gg92jYzBhMA4GA1UdDwEB/wQEAwIBBjAPBgNVHRMBAf8EBTADAQH/MB0GA1UdDgQWBBRYwB5fkUWlZql6zJChkyLQKsXF+jAfBgNVHSMEGDAWgBRYwB5f"
        + "kUWlZql6zJChkyLQKsXF+jAKBggqhkjOPQQDAwNpADBmAjEAj1nHeXZp+13NWBNa+EDsDP8G1WWg1tCMWP/WHPqpaVo0jhsweNFZgSs0eE7wYI4qAjEA2WB9ot98"
        + "sIkoF3vZYdd3/VtWB5b9TNMea7Ix/stJ5TfcLLeABLE4BNJOsQ4vnBHJ";

    private const string FulcioIntermediate =
        "MIICGjCCAaGgAwIBAgIUALnViVfnU0brJasmRkHrn/UnfaQwCgYIKoZIzj0EAwMwKjEVMBMGA1UEChMMc2lnc3RvcmUuZGV2MREwDwYDVQQDEwhzaWdzdG9yZTAe"
        + "Fw0yMjA0MTMyMDA2MTVaFw0zMTEwMDUxMzU2NThaMDcxFTATBgNVBAoTDHNpZ3N0b3JlLmRldjEeMBwGA1UEAxMVc2lnc3RvcmUtaW50ZXJtZWRpYXRlMHYwEAYH"
        + "KoZIzj0CAQYFK4EEACIDYgAE8RVS/ysH+NOvuDZyPIZtilgUF9NlarYpAd9HP1vBBH1U5CV77LSS7s0ZiH4nE7Hv7ptS6LvvR/STk798LVgMzLlJ4HeIfF3tHSae"
        + "xLcYpSASr1kS0N/RgBJz/9jWCiXno3sweTAOBgNVHQ8BAf8EBAMCAQYwEwYDVR0lBAwwCgYIKwYBBQUHAwMwEgYDVR0TAQH/BAgwBgEB/wIBADAdBgNVHQ4EFgQU"
        + "39Ppz1YkEZb5qNjpKFWixi4YZD8wHwYDVR0jBBgwFoAUWMAeX5FFpWapesyQoZMi0CrFxfowCgYIKoZIzj0EAwMDZwAwZAIwPCsQK4DYiZYDPIaDi5HFKnfxXx6A"
        + "SSVmERfsynYBiX2X6SJRnZU84/9DZdnFvvxmAjBOt6QpBlc4J/0DxvkTCqpclvziL6BCCPnjdlIB3Pu3BxsPmygUY7Ii2zbdCdliiow=";

    private const string RekorKey =
        "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE2G2Y+2tabdTV5BcGiBIx0a9fAFwrkBbmLSGtks4L3qX6yYY0zufBnhC8Ur/iy55GhWP/9A/bY2LhC30M9+RYtw==";

    /// <summary>
    /// Reads GitHub's answer from <see cref="AttestationsUrl"/> and checks that one of its
    /// attestations is build provenance from this repository's release workflow for
    /// <paramref name="assetName"/> with SHA-256 <paramref name="sha256"/> (lowercase hex).
    /// False with a reason otherwise.
    /// </summary>
    public static bool TryVerify(ReadOnlySpan<byte> answer, string assetName, string sha256, out string error) =>
        TryVerify(answer, assetName, sha256, Expected, out error);

    internal static bool TryVerify(ReadOnlySpan<byte> answer, string assetName, string sha256, Identity identity, out string error)
    {
        JsonElement attestations;
        try
        {
            using var document = JsonDocument.Parse(answer.ToArray(), new JsonDocumentOptions { MaxDepth = 32 });
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("attestations", out var list)
                || list.ValueKind != JsonValueKind.Array)
            {
                error = "GitHub's answer has no attestations";
                return false;
            }
            attestations = list.Clone();
        }
        catch (JsonException)
        {
            error = "GitHub's answer could not be read";
            return false;
        }

        // Other attestations (such as GitHub's own release attestation) are not evidence of who
        // built the file: only SLSA provenance counts. Report the first failure if none passes.
        error = "no build provenance attestation from the release workflow";
        string? firstFailure = null;
        foreach (var attestation in attestations.EnumerateArray())
        {
            if (attestation.ValueKind != JsonValueKind.Object || !attestation.TryGetProperty("bundle", out var bundle))
            {
                continue;
            }
            try
            {
                VerifyBundle(bundle, assetName, sha256, identity);
                error = "";
                return true;
            }
            catch (NotProvenanceException)
            {
            }
            catch (Exception exception) when (exception is ProvenanceException or JsonException or FormatException
                or CryptographicException or AsnContentException or InvalidOperationException or KeyNotFoundException)
            {
                firstFailure ??= exception is ProvenanceException ? exception.Message : $"malformed attestation ({exception.Message})";
            }
        }
        error = firstFailure ?? error;
        return false;
    }

    private static void VerifyBundle(JsonElement bundle, string assetName, string sha256, Identity identity)
    {
        var envelope = bundle.GetProperty("dsseEnvelope");
        if (Text(envelope, "payloadType") != InTotoPayloadType)
        {
            throw new NotProvenanceException();
        }
        var payload = Convert.FromBase64String(Text(envelope, "payload"));
        using var statementDocument = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 32 });
        var statement = statementDocument.RootElement;
        if (Text(statement, "predicateType") != SlsaProvenance)
        {
            throw new NotProvenanceException();
        }

        var signatures = envelope.GetProperty("signatures");
        if (signatures.GetArrayLength() != 1)
        {
            throw new ProvenanceException("the envelope must have exactly one signature");
        }
        var signature = Convert.FromBase64String(Text(signatures[0], "sig"));

        var material = bundle.GetProperty("verificationMaterial");
        using var leaf = X509CertificateLoader.LoadCertificate(LeafCertificate(material));

        // 1. Rekor: a signed promise that this exact signature was logged, and when.
        var loggedAt = VerifyLogEntry(material, payload, signature, leaf);

        // 2. Certificate chain, at the time of logging (the certificate is valid for 10 minutes).
        VerifyChain(leaf, loggedAt);

        // 3. Who signed: this repository's release workflow on a GitHub-hosted runner.
        VerifyIdentity(leaf, identity);

        // 4. The signature over the statement (DSSE pre-authentication encoding).
        using (var key = leaf.GetECDsaPublicKey() ?? throw new ProvenanceException("the certificate has no ECDSA key"))
        {
            if (key.KeySize != 256
                || !key.VerifyData(PreAuthenticationEncoding(InTotoPayloadType, payload), signature,
                    HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence))
            {
                throw new ProvenanceException("the attestation's signature is not valid");
            }
        }

        // 5. What was built: this file, by the same workflow.
        VerifyStatement(statement, assetName, sha256, identity);
    }

    private static byte[] LeafCertificate(JsonElement material)
    {
        // Bundle v0.3: "certificate"; older bundles: the first of "x509CertificateChain".
        if (material.TryGetProperty("certificate", out var certificate))
        {
            return Convert.FromBase64String(Text(certificate, "rawBytes"));
        }
        if (material.TryGetProperty("x509CertificateChain", out var chain))
        {
            return Convert.FromBase64String(Text(chain.GetProperty("certificates")[0], "rawBytes"));
        }
        throw new ProvenanceException("the attestation has no certificate");
    }

    /// <summary>Verifies Rekor's signed entry timestamp and returns the time the entry was logged.</summary>
    private static DateTimeOffset VerifyLogEntry(JsonElement material, byte[] payload, byte[] signature, X509Certificate2 leaf)
    {
        using var rekor = ECDsa.Create();
        var rekorKey = Convert.FromBase64String(RekorKey);
        rekor.ImportSubjectPublicKeyInfo(rekorKey, out _);
        var logId = Convert.ToHexStringLower(SHA256.HashData(rekorKey));

        if (!material.TryGetProperty("tlogEntries", out var entries) || entries.ValueKind != JsonValueKind.Array)
        {
            throw new ProvenanceException("the attestation is not in the transparency log");
        }
        foreach (var entry in entries.EnumerateArray())
        {
            var entryLogId = Convert.ToHexStringLower(Convert.FromBase64String(Text(entry.GetProperty("logId"), "keyId")));
            if (entryLogId != logId || !entry.TryGetProperty("inclusionPromise", out var promise))
            {
                continue;
            }
            var body = Text(entry, "canonicalizedBody");
            var integratedTime = Number(entry, "integratedTime");
            var logIndex = Number(entry, "logIndex");
            // Rekor signs the canonical JSON of these four fields: sorted keys, no spaces. The body
            // is base64 and the rest are numbers or hex, so nothing needs escaping.
            var signed = Encoding.UTF8.GetBytes(
                $"{{\"body\":\"{body}\",\"integratedTime\":{integratedTime},\"logID\":\"{logId}\",\"logIndex\":{logIndex}}}");
            if (body.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '+' or '/' or '='))
                || !rekor.VerifyData(signed, Convert.FromBase64String(Text(promise, "signedEntryTimestamp")),
                    HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence))
            {
                throw new ProvenanceException("the transparency log's promise is not valid");
            }
            VerifyLoggedEnvelope(Convert.FromBase64String(body), payload, signature, leaf);
            return DateTimeOffset.FromUnixTimeSeconds(integratedTime);
        }
        throw new ProvenanceException("the attestation has no signed entry from Sigstore's transparency log");
    }

    /// <summary>The logged entry must be for this payload, this signature and this certificate.</summary>
    private static void VerifyLoggedEnvelope(byte[] body, byte[] payload, byte[] signature, X509Certificate2 leaf)
    {
        using var document = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 16 });
        var entry = document.RootElement;
        if (Text(entry, "kind") != "dsse" || Text(entry, "apiVersion") != "0.0.1")
        {
            throw new ProvenanceException("the transparency log entry has an unknown format");
        }
        var spec = entry.GetProperty("spec");
        var payloadHash = spec.GetProperty("payloadHash");
        if (Text(payloadHash, "algorithm") != "sha256"
            || Text(payloadHash, "value") != Convert.ToHexStringLower(SHA256.HashData(payload)))
        {
            throw new ProvenanceException("the transparency log entry is for another statement");
        }
        var logged = spec.GetProperty("signatures");
        if (logged.GetArrayLength() != 1
            || !Convert.FromBase64String(Text(logged[0], "signature")).AsSpan().SequenceEqual(signature))
        {
            throw new ProvenanceException("the transparency log entry is for another signature");
        }
        // "verifier" is the certificate in PEM, base64-encoded once more.
        var pem = Encoding.ASCII.GetString(Convert.FromBase64String(Text(logged[0], "verifier")));
        using var verifier = X509Certificate2.CreateFromPem(pem);
        if (!verifier.RawData.AsSpan().SequenceEqual(leaf.RawData))
        {
            throw new ProvenanceException("the transparency log entry is for another certificate");
        }
    }

    private static void VerifyChain(X509Certificate2 leaf, DateTimeOffset loggedAt)
    {
        if (loggedAt < leaf.NotBefore || loggedAt > leaf.NotAfter)
        {
            throw new ProvenanceException("the attestation was logged outside its certificate's validity");
        }
        using var root = X509CertificateLoader.LoadCertificate(Convert.FromBase64String(FulcioRoot));
        using var intermediate = X509CertificateLoader.LoadCertificate(Convert.FromBase64String(FulcioIntermediate));
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(root);
        chain.ChainPolicy.ExtraStore.Add(intermediate);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.DisableCertificateDownloads = true;
        chain.ChainPolicy.VerificationTime = loggedAt.UtcDateTime;
        chain.ChainPolicy.ApplicationPolicy.Add(new Oid(CodeSigningEku));
        if (!chain.Build(leaf))
        {
            var status = string.Join(", ", chain.ChainStatus.Select(s => s.Status));
            throw new ProvenanceException($"the certificate is not from Sigstore's Fulcio CA ({status})");
        }
        var top = chain.ChainElements[^1].Certificate;
        if (!top.RawData.AsSpan().SequenceEqual(root.RawData))
        {
            throw new ProvenanceException("the certificate is not from Sigstore's Fulcio CA");
        }
    }

    private static void VerifyIdentity(X509Certificate2 leaf, Identity identity)
    {
        var san = SubjectAlternativeUri(leaf);
        var prefix = $"{identity.RepositoryUrl}/{identity.WorkflowPath}@";
        if (san is null || !san.StartsWith(prefix, StringComparison.Ordinal) || !IsReleaseRef(san[prefix.Length..]))
        {
            throw new ProvenanceException($"signed by {san ?? "an unknown identity"}, not this repository's release workflow");
        }
        var gitRef = san[prefix.Length..];
        if (Extension(leaf, ExtIssuer) != OidcIssuer
            || Extension(leaf, ExtBuildSignerUri) != san
            || Extension(leaf, ExtSourceRepositoryUri) != identity.RepositoryUrl
            || Extension(leaf, ExtSourceRepositoryId) != identity.RepositoryId
            || Extension(leaf, ExtSourceRepositoryRef) != gitRef)
        {
            throw new ProvenanceException("the certificate does not name this repository");
        }
        if (Extension(leaf, ExtRunnerEnvironment) != "github-hosted")
        {
            throw new ProvenanceException("not built on a GitHub-hosted runner");
        }
    }

    /// <summary><c>refs/heads/main</c> (Run workflow) or a release tag like <c>refs/tags/v0.4.0</c>.</summary>
    private static bool IsReleaseRef(string gitRef)
    {
        if (gitRef == "refs/heads/main")
        {
            return true;
        }
        const string tags = "refs/tags/v";
        return gitRef.StartsWith(tags, StringComparison.Ordinal)
            && UpdateCheck.TryParseVersion(gitRef[tags.Length..], out _);
    }

    private static void VerifyStatement(JsonElement statement, string assetName, string sha256, Identity identity)
    {
        if (Text(statement, "_type") != StatementType)
        {
            throw new ProvenanceException("the attestation is not an in-toto statement");
        }
        var workflow = statement.GetProperty("predicate").GetProperty("buildDefinition")
            .GetProperty("externalParameters").GetProperty("workflow");
        if (Text(workflow, "repository") != identity.RepositoryUrl || Text(workflow, "path") != identity.WorkflowPath)
        {
            throw new ProvenanceException("the provenance names another workflow");
        }
        foreach (var subject in statement.GetProperty("subject").EnumerateArray())
        {
            if (subject.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String
                && name.GetString() == assetName
                && subject.TryGetProperty("digest", out var digest) && digest.ValueKind == JsonValueKind.Object
                && digest.TryGetProperty("sha256", out var value) && value.ValueKind == JsonValueKind.String
                && string.Equals(value.GetString(), sha256, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }
        throw new ProvenanceException($"the provenance does not list {assetName} with this checksum");
    }

    /// <summary>DSSE v1 PAE: "DSSEv1 " len(type) " " type " " len(body) " " body.</summary>
    internal static byte[] PreAuthenticationEncoding(string payloadType, byte[] payload)
    {
        var type = Encoding.UTF8.GetBytes(payloadType);
        var header = Encoding.ASCII.GetBytes(
            string.Create(CultureInfo.InvariantCulture, $"DSSEv1 {type.Length} {payloadType} {payload.Length} "));
        return [.. header, .. payload];
    }

    /// <summary>The URI in the certificate's subject alternative name (Fulcio puts the workflow there).</summary>
    private static string? SubjectAlternativeUri(X509Certificate2 certificate)
    {
        var extension = certificate.Extensions["2.5.29.17"];
        if (extension is null)
        {
            return null;
        }
        var reader = new AsnReader(extension.RawData, AsnEncodingRules.DER).ReadSequence();
        var uriTag = new Asn1Tag(TagClass.ContextSpecific, 6);
        string? uri = null;
        while (reader.HasData)
        {
            if (reader.PeekTag() == uriTag)
            {
                if (uri is not null)
                {
                    return null;    // more than one URI: ambiguous
                }
                uri = reader.ReadCharacterString(UniversalTagNumber.IA5String, uriTag);
            }
            else
            {
                reader.ReadEncodedValue();
            }
        }
        return uri;
    }

    /// <summary>A Fulcio extension's value (a DER UTF8String), or null if the certificate has none.</summary>
    private static string? Extension(X509Certificate2 certificate, string oid) =>
        certificate.Extensions[oid] is { } extension
            ? new AsnReader(extension.RawData, AsnEncodingRules.DER).ReadCharacterString(UniversalTagNumber.UTF8String)
            : null;

    private static string Text(JsonElement element, string name) =>
        element.GetProperty(name) is { ValueKind: JsonValueKind.String } value
            ? value.GetString()!
            : throw new ProvenanceException($"\"{name}\" is missing");

    /// <summary>Rekor numbers arrive as JSON strings (protobuf int64) or numbers.</summary>
    private static long Number(JsonElement element, string name)
    {
        var value = element.GetProperty(name);
        var text = value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText();
        return long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            ? number
            : throw new ProvenanceException($"\"{name}\" is not a number");
    }

    private sealed class ProvenanceException(string message) : Exception(message);

    /// <summary>An attestation of another kind, skipped without counting as a failure.</summary>
    private sealed class NotProvenanceException() : Exception("not build provenance");
}
