using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TalentReservoir.IntegrationTests;

/// <summary>
/// A software WebAuthn authenticator for tests (ADR 0021): ES256 keys, "none" attestation, user presence and
/// verification set. It answers the JSON the server's options ask for, as a browser's
/// <c>PublicKeyCredential.toJSON()</c> would.
/// </summary>
public sealed class SoftAuthenticator(string origin)
{
    private sealed record Credential(byte[] Id, ECDsa Key, byte[] UserHandle, string RpId)
    {
        public uint SignCount { get; set; }
    }

    private readonly List<Credential> _credentials = [];

    /// <summary>The origin the "browser" reports; a test may change it to play a phishing site.</summary>
    public string Origin { get; set; } = origin;

    public int Count => _credentials.Count;

    /// <summary>Answers <c>navigator.credentials.create(options)</c>.</summary>
    public JsonObject Create(JsonElement options)
    {
        var rpId = options.GetProperty("rp").GetProperty("id").GetString()!;
        var userHandle = FromB64(options.GetProperty("user").GetProperty("id").GetString()!);
        var challenge = options.GetProperty("challenge").GetString()!;
        var credential = new Credential(RandomNumberGenerator.GetBytes(32), ECDsa.Create(ECCurve.NamedCurves.nistP256), userHandle, rpId);
        _credentials.Add(credential);

        var clientData = ClientData("webauthn.create", challenge);
        var p = credential.Key.ExportParameters(false);
        var coseKey = Cbor.Map(
            (Cbor.Int(1), Cbor.Int(2)),          // kty: EC2
            (Cbor.Int(3), Cbor.Int(-7)),         // alg: ES256
            (Cbor.Int(-1), Cbor.Int(1)),         // crv: P-256
            (Cbor.Int(-2), Cbor.Bytes(p.Q.X!)),
            (Cbor.Int(-3), Cbor.Bytes(p.Q.Y!)));
        var authData = AuthData(rpId, credential.SignCount, attested: [.. new byte[16], .. BigEndian16(credential.Id.Length), .. credential.Id, .. coseKey]);
        var attestation = Cbor.Map(
            (Cbor.Text("fmt"), Cbor.Text("none")),
            (Cbor.Text("attStmt"), Cbor.Map()),
            (Cbor.Text("authData"), Cbor.Bytes(authData)));
        return new JsonObject
        {
            ["id"] = B64(credential.Id),
            ["rawId"] = B64(credential.Id),
            ["type"] = "public-key",
            ["authenticatorAttachment"] = "platform",
            ["clientExtensionResults"] = new JsonObject(),
            ["response"] = new JsonObject
            {
                ["clientDataJSON"] = B64(clientData),
                ["attestationObject"] = B64(attestation),
                ["transports"] = new JsonArray("internal"),
            },
        };
    }

    /// <summary>Answers <c>navigator.credentials.get(options)</c> with the first matching credential (or a given one).</summary>
    public JsonObject Get(JsonElement options, int? which = null)
    {
        var rpId = options.TryGetProperty("rpId", out var r) ? r.GetString()! : throw new InvalidOperationException("No rpId.");
        var allowed = options.TryGetProperty("allowCredentials", out var allow)
            ? allow.EnumerateArray().Select(a => a.GetProperty("id").GetString()!).ToHashSet()
            : null;
        var candidates = _credentials.Where(c => c.RpId == rpId && (allowed is null || allowed.Count == 0 || allowed.Contains(B64(c.Id)))).ToList();
        var credential = which is { } i ? _credentials[i] : candidates.FirstOrDefault() ?? throw new InvalidOperationException("No credential for this site.");
        credential.SignCount++;
        var clientData = ClientData("webauthn.get", options.GetProperty("challenge").GetString()!);
        var authData = AuthData(credential.RpId, credential.SignCount, attested: null);
        var signature = credential.Key.SignData([.. authData, .. SHA256.HashData(clientData)], HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        return new JsonObject
        {
            ["id"] = B64(credential.Id),
            ["rawId"] = B64(credential.Id),
            ["type"] = "public-key",
            ["authenticatorAttachment"] = "platform",
            ["clientExtensionResults"] = new JsonObject(),
            ["response"] = new JsonObject
            {
                ["clientDataJSON"] = B64(clientData),
                ["authenticatorData"] = B64(authData),
                ["signature"] = B64(signature),
                ["userHandle"] = B64(credential.UserHandle),
            },
        };
    }

    private byte[] ClientData(string type, string challenge) =>
        Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { type, challenge, origin = Origin, crossOrigin = false }));

    private static byte[] AuthData(string rpId, uint signCount, byte[]? attested)
    {
        const byte userPresent = 0x01, userVerified = 0x04, attestedData = 0x40;
        var flags = (byte)(userPresent | userVerified | (attested is null ? 0 : attestedData));
        var count = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(count, signCount);
        return [.. SHA256.HashData(Encoding.UTF8.GetBytes(rpId)), flags, .. count, .. attested ?? []];
    }

    private static byte[] BigEndian16(int value) => [(byte)(value >> 8), (byte)value];

    public static string B64(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static byte[] FromB64(string s)
    {
        var b = s.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(b.PadRight(b.Length + (4 - b.Length % 4) % 4, '='));
    }

    /// <summary>Just enough CBOR (RFC 8949) for an attestation object and a COSE key.</summary>
    private static class Cbor
    {
        public static byte[] Int(long v) => v >= 0 ? Head(0, (ulong)v) : Head(1, (ulong)(-1 - v));

        public static byte[] Bytes(byte[] b) => [.. Head(2, (ulong)b.Length), .. b];

        public static byte[] Text(string s)
        {
            var b = Encoding.UTF8.GetBytes(s);
            return [.. Head(3, (ulong)b.Length), .. b];
        }

        public static byte[] Map(params (byte[] Key, byte[] Value)[] entries) =>
            [.. Head(5, (ulong)entries.Length), .. entries.SelectMany(e => e.Key.Concat(e.Value))];

        private static byte[] Head(int major, ulong value)
        {
            var m = (byte)(major << 5);
            if (value < 24) return [(byte)(m | (byte)value)];
            if (value <= byte.MaxValue) return [(byte)(m | 24), (byte)value];
            if (value <= ushort.MaxValue) return [(byte)(m | 25), (byte)(value >> 8), (byte)value];
            var four = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(four, (uint)value);
            return [(byte)(m | 26), .. four];
        }
    }
}
