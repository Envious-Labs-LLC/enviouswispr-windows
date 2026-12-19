using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;

namespace EnviousWispr.Core.Security;

/// <summary>
/// Pure-C# RFC 8032 Ed25519 signature verifier using <see cref="SHA512"/> and <see cref="BigInteger"/>
/// over GF(2^255 - 19) on the twisted Edwards curve (-x^2 + y^2 = 1 + d * x^2 * y^2).
/// </summary>
public static class Ed25519Verifier
{
    public const int PublicKeyByteLength = 32;
    public const int SignatureByteLength = 64;

    private static readonly BigInteger FieldPrime = (BigInteger.One << 255) - 19;
    private static readonly BigInteger GroupOrder =
        (BigInteger.One << 252) + BigInteger.Parse("27742317777372353535851937790883648493", CultureInfo.InvariantCulture);
    private static readonly BigInteger FieldPrimeMinus5Over8 = (FieldPrime - 5) >> 3;
    private static readonly BigInteger SqrtMinusOne = BigInteger.ModPow(2, (FieldPrime - 1) >> 2, FieldPrime);
    private static readonly BigInteger CurveD = Mod((-121665) * ModInverse(121666));
    private static readonly BigInteger TwoCurveD = Mod(2 * CurveD);
    private static readonly ExtendedPoint BasePoint = CreateBasePoint();

    /// <summary>
    /// Verifies an RFC 8032 Ed25519 <paramref name="signature"/> (64 bytes) over <paramref name="message"/>
    /// against <paramref name="publicKey"/> (32 bytes).
    /// </summary>
    public static bool Verify(
        ReadOnlySpan<byte> publicKey,
        ReadOnlySpan<byte> message,
        ReadOnlySpan<byte> signature)
    {
        if (publicKey.Length != PublicKeyByteLength || signature.Length != SignatureByteLength)
        {
            return false;
        }

        var rBytes = signature[..PublicKeyByteLength];
        var s = new BigInteger(signature[PublicKeyByteLength..], isUnsigned: true, isBigEndian: false);
        if (s >= GroupOrder)
        {
            return false;
        }

        if (!TryDecodePoint(publicKey, out var pointA) || IsSmallOrder(pointA))
        {
            return false;
        }

        if (!TryDecodePoint(rBytes, out var pointR))
        {
            return false;
        }

        Span<byte> digest = stackalloc byte[SignatureByteLength];
        using (var sha512 = IncrementalHash.CreateHash(HashAlgorithmName.SHA512))
        {
            sha512.AppendData(rBytes);
            sha512.AppendData(publicKey);
            sha512.AppendData(message);
            if (!sha512.TryGetHashAndReset(digest, out var written) || written != SignatureByteLength)
            {
                return false;
            }
        }

        var k = new BigInteger(digest, isUnsigned: true, isBigEndian: false) % GroupOrder;
        var lhs = ScalarMultiply(BasePoint, s);
        var rhs = Add(pointR, ScalarMultiply(pointA, k));
        return AreEqual(lhs, rhs);
    }

    /// <summary>
    /// Verifies a standard Base64-encoded 64-byte Ed25519 signature against a standard Base64-encoded
    /// 32-byte public key.
    /// </summary>
    public static bool TryVerifyBase64(
        string? publicKeyBase64,
        ReadOnlySpan<byte> message,
        string? signatureBase64)
    {
        if (string.IsNullOrWhiteSpace(publicKeyBase64) || string.IsNullOrWhiteSpace(signatureBase64))
        {
            return false;
        }

        Span<byte> keyBytes = stackalloc byte[PublicKeyByteLength];
        Span<byte> sigBytes = stackalloc byte[SignatureByteLength];
        if (!Convert.TryFromBase64String(publicKeyBase64.Trim(), keyBytes, out var keyLength) ||
            keyLength != PublicKeyByteLength ||
            !Convert.TryFromBase64String(signatureBase64.Trim(), sigBytes, out var sigLength) ||
            sigLength != SignatureByteLength)
        {
            return false;
        }

        return Verify(keyBytes, message, sigBytes);
    }

    private static ExtendedPoint CreateBasePoint()
    {
        var y = Mod(4 * ModInverse(5));
        if (!TryRecoverX(y, expectedSign: 0, out var x))
        {
            throw new InvalidOperationException("Failed to initialize Ed25519 base point.");
        }

        return new ExtendedPoint(x, y, BigInteger.One, Mod(x * y));
    }

    private static bool TryDecodePoint(ReadOnlySpan<byte> encoded, out ExtendedPoint point)
    {
        if (encoded.Length != PublicKeyByteLength)
        {
            point = default;
            return false;
        }

        var xSign = (encoded[31] >> 7) & 1;
        Span<byte> yBytes = stackalloc byte[PublicKeyByteLength];
        encoded.CopyTo(yBytes);
        yBytes[31] &= 0x7F;

        var y = new BigInteger(yBytes, isUnsigned: true, isBigEndian: false);
        if (y >= FieldPrime || !TryRecoverX(y, xSign, out var x))
        {
            point = default;
            return false;
        }

        point = new ExtendedPoint(x, y, BigInteger.One, Mod(x * y));
        return true;
    }

    private static bool TryRecoverX(BigInteger y, int expectedSign, out BigInteger x)
    {
        var y2 = Mod(y * y);
        var u = Mod(y2 - BigInteger.One);
        var v = Mod((CurveD * y2) + BigInteger.One);
        if (v.IsZero)
        {
            x = BigInteger.Zero;
            return false;
        }

        var v3 = Mod(Mod(v * v) * v);
        var v7 = Mod(Mod(v3 * v3) * v);
        var uv7 = Mod(u * v7);
        var candidate = Mod(Mod(u * v3) * BigInteger.ModPow(uv7, FieldPrimeMinus5Over8, FieldPrime));

        var vx2 = Mod(v * Mod(candidate * candidate));
        if (vx2 != u)
        {
            if (vx2 != Mod(-u))
            {
                x = BigInteger.Zero;
                return false;
            }

            candidate = Mod(candidate * SqrtMinusOne);
        }

        if (candidate.IsZero && expectedSign == 1)
        {
            x = BigInteger.Zero;
            return false;
        }

        if ((int)(candidate & BigInteger.One) != expectedSign)
        {
            candidate = FieldPrime - candidate;
        }

        x = candidate;
        return true;
    }

    private static bool IsSmallOrder(ExtendedPoint point)
    {
        var doubled = Double(Double(Double(point)));
        return AreEqual(doubled, ExtendedPoint.Identity);
    }

    private static ExtendedPoint ScalarMultiply(ExtendedPoint point, BigInteger scalar)
    {
        var result = ExtendedPoint.Identity;
        var addend = point;
        while (scalar.Sign > 0)
        {
            if ((scalar & BigInteger.One) != 0)
            {
                result = Add(result, addend);
            }

            scalar >>= 1;
            if (scalar.Sign > 0)
            {
                addend = Double(addend);
            }
        }

        return result;
    }

    private static ExtendedPoint Add(ExtendedPoint p1, ExtendedPoint p2)
    {
        var a = Mod((p1.Y - p1.X) * (p2.Y - p2.X));
        var b = Mod((p1.Y + p1.X) * (p2.Y + p2.X));
        var c = Mod(Mod(p1.T * TwoCurveD) * p2.T);
        var d = Mod(2 * Mod(p1.Z * p2.Z));
        var e = Mod(b - a);
        var f = Mod(d - c);
        var g = Mod(d + c);
        var h = Mod(b + a);

        return new ExtendedPoint(
            Mod(e * f),
            Mod(g * h),
            Mod(f * g),
            Mod(e * h));
    }

    private static ExtendedPoint Double(ExtendedPoint p)
    {
        var a = Mod(p.X * p.X);
        var b = Mod(p.Y * p.Y);
        var c = Mod(2 * Mod(p.Z * p.Z));
        var h = Mod(-(a + b));
        var sumXy = p.X + p.Y;
        var e = Mod(Mod(sumXy * sumXy) - a - b);
        var g = Mod(b - a);
        var f = Mod(g - c);

        return new ExtendedPoint(
            Mod(e * f),
            Mod(g * h),
            Mod(f * g),
            Mod(e * h));
    }

    private static bool AreEqual(ExtendedPoint p1, ExtendedPoint p2) =>
        Mod((p1.X * p2.Z) - (p2.X * p1.Z)).IsZero &&
        Mod((p1.Y * p2.Z) - (p2.Y * p1.Z)).IsZero;

    private static BigInteger Mod(BigInteger value)
    {
        var remainder = value % FieldPrime;
        return remainder.Sign < 0 ? remainder + FieldPrime : remainder;
    }

    private static BigInteger ModInverse(BigInteger value) =>
        BigInteger.ModPow(Mod(value), FieldPrime - 2, FieldPrime);

    private readonly record struct ExtendedPoint(BigInteger X, BigInteger Y, BigInteger Z, BigInteger T)
    {
        public static ExtendedPoint Identity { get; } = new(BigInteger.Zero, BigInteger.One, BigInteger.One, BigInteger.Zero);
    }
}
