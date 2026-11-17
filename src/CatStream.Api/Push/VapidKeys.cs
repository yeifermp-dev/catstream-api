using System.Security.Cryptography;
using Microsoft.IdentityModel.Tokens;

namespace CatStream.Api;

public static class VapidKeys
{
    public const int PrivateKeyBytes = 32;
    public const int PublicKeyBytes = 65;
    public const int MaxPrivateMaterialBytes = 16 * 1024;

    private static string Encode(byte[] bytes)
    {
        return Base64UrlEncoder.Encode(bytes);
    }

    public static bool TryLoadPair(string publicKey, string privateMaterial, string privateSourceName, out string privateKey, out string error)
    {
        privateKey = "";
        if (!TryDecodePublic(publicKey, out var publicBytes, out error))
        {
            return false;
        }

        if (!TryDecodePrivate(privateMaterial, privateSourceName, out var privateBytes, out error))
        {
            return false;
        }

        if (!Matches(publicBytes, privateBytes))
        {
            CryptographicOperations.ZeroMemory(privateBytes);
            error = privateSourceName + " does not match CATSTREAM_VAPID_PUBLIC_KEY.";
            return false;
        }

        privateKey = Encode(privateBytes);
        CryptographicOperations.ZeroMemory(privateBytes);
        error = "";
        return true;
    }

    public static bool TryReadPrivateFile(string path, out string material, out string error)
    {
        material = "";
        error = "";
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Attributes.HasFlag(FileAttributes.Directory))
            {
                error = "CATSTREAM_VAPID_PRIVATE_KEY_FILE could not be read.";
                return false;
            }

            if (info.Length is 0 or > MaxPrivateMaterialBytes)
            {
                error = "CATSTREAM_VAPID_PRIVATE_KEY_FILE is not a P-256 private key.";
                return false;
            }

            if (!OperatingSystem.IsWindows())
            {
                var mode = File.GetUnixFileMode(path);
                var shared = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
                    | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
                if ((mode & shared) != 0 || (mode & UnixFileMode.UserRead) == 0)
                {
                    error = "CATSTREAM_VAPID_PRIVATE_KEY_FILE must be readable by the owner only (mode 0600).";
                    return false;
                }
            }

            material = File.ReadAllText(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            error = "CATSTREAM_VAPID_PRIVATE_KEY_FILE could not be read.";
            return false;
        }
    }

    public static bool IsSubject(string? subject)
    {
        if (string.IsNullOrWhiteSpace(subject) || subject.Length > 320 || subject.Any(char.IsWhiteSpace))
        {
            return false;
        }

        if (subject.StartsWith("mailto:", StringComparison.Ordinal))
        {
            var address = subject["mailto:".Length..];
            var at = address.IndexOf('@');
            return at > 0 && at < address.Length - 1 && address.IndexOf('@', at + 1) < 0;
        }

        return Uri.TryCreate(subject, UriKind.Absolute, out var uri)
            && uri.Scheme is "https" or "http"
            && !string.IsNullOrEmpty(uri.Host);
    }

    private static bool TryDecodePublic(string publicKey, out byte[] bytes, out string error)
    {
        bytes = [];
        error = "CATSTREAM_VAPID_PUBLIC_KEY must be a base64url uncompressed P-256 public key.";
        try
        {
            bytes = Base64UrlEncoder.DecodeBytes(publicKey);
        }
        catch (FormatException)
        {
            return false;
        }

        if (bytes.Length != PublicKeyBytes || bytes[0] != 0x04)
        {
            return false;
        }

        try
        {
            using var point = ECDiffieHellman.Create(new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint
                {
                    X = bytes[1..33],
                    Y = bytes[33..65],
                },
            });
            error = "";
            return true;
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    private static bool TryDecodePrivate(string material, string privateSourceName, out byte[] bytes, out string error)
    {
        bytes = [];
        var text = material.Trim();
        if (text.Contains("PRIVATE KEY", StringComparison.Ordinal))
        {
            try
            {
                using var ecdsa = ECDsa.Create();
                ecdsa.ImportFromPem(text);
                var parameters = ecdsa.ExportParameters(true);
                if (ecdsa.KeySize != 256 || parameters.D is null)
                {
                    error = privateSourceName + " is not a P-256 private key.";
                    return false;
                }

                bytes = Pad32(parameters.D);
                CryptographicOperations.ZeroMemory(parameters.D);
                error = "";
                return true;
            }
            catch (Exception ex) when (ex is CryptographicException or ArgumentException or FormatException)
            {
                error = privateSourceName + " is not a P-256 private key.";
                return false;
            }
        }

        try
        {
            var decoded = Base64UrlEncoder.DecodeBytes(text);
            if (decoded.Length is < 1 or > PrivateKeyBytes)
            {
                error = privateSourceName + " must be a base64url 32-byte P-256 private key or a PEM EC private key.";
                return false;
            }

            bytes = Pad32(decoded);
            CryptographicOperations.ZeroMemory(decoded);
            error = "";
            return true;
        }
        catch (FormatException)
        {
            error = privateSourceName + " must be a base64url 32-byte P-256 private key or a PEM EC private key.";
            return false;
        }
    }

    private static bool Matches(byte[] publicBytes, byte[] privateBytes)
    {
        try
        {
            using var signer = ECDsa.Create(new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                D = privateBytes,
                Q = new ECPoint
                {
                    X = publicBytes[1..33],
                    Y = publicBytes[33..65],
                },
            });
            var data = "vapid"u8.ToArray();
            var signature = signer.SignData(data, HashAlgorithmName.SHA256);
            using var verifier = ECDsa.Create(new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint
                {
                    X = publicBytes[1..33],
                    Y = publicBytes[33..65],
                },
            });
            return verifier.VerifyData(data, signature, HashAlgorithmName.SHA256);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    private static byte[] Pad32(byte[] value)
    {
        if (value.Length == PrivateKeyBytes)
        {
            return value.ToArray();
        }

        var padded = new byte[PrivateKeyBytes];
        value.CopyTo(padded, PrivateKeyBytes - value.Length);
        return padded;
    }
}
