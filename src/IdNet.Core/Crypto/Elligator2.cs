using System.Numerics;
using System.Security.Cryptography;

namespace IdNet.Core.Crypto;

/// <summary>Elligator2 for Curve25519: maps between Montgomery u-coordinates (X25519 public
/// keys) and 32-byte "representatives" that are indistinguishable from uniform random bytes.
/// Used so that ephemeral keys on the wire do not look like Curve25519 points (a DPI
/// fingerprint: top bit always clear, subgroup-revealing low bits, ...).
///
/// This is a port of Monocypher's Elligator scheme (<c>crypto_elligator_map</c> and friends,
/// <c>src/monocypher.c</c>), https://github.com/LoupVaillant/Monocypher at commit
/// f5f0a19a5dc6c14a49adb3cd63ea79a60f6ba77b (BSD-2-Clause OR CC0-1.0). The steps, constants
/// and edge-case behaviour follow Monocypher line by line, and the tests use its vectors.
///
/// <b>Dirty keys.</b> <see cref="GenerateHiddenKeyPair"/> does not encode the ordinary
/// ("clean") X25519 public key. A clean key is always in the prime-order subgroup, and that is
/// visible: about half of all curve points have a representative, but only one point in eight is
/// in that subgroup, so representatives of clean keys decode to points that an observer can test
/// for subgroup membership (multiply by the group order) — a perfect distinguisher. Monocypher's
/// fix (<c>crypto_x25519_dirty_fast</c> + <c>crypto_elligator_key_pair</c>), followed here, adds
/// the low-order point [c]·lop, with c = the 3 least significant bits of the raw private key, so
/// the encoded point is uniform over the whole curve. Those 3 bits are cleared by X25519 clamping
/// and are not key material, and the peer's clamped scalar (a multiple of 8) annihilates the
/// low-order component, so DH against the dirty key equals DH against the clean one. The two
/// most significant bits of every representative are random tweak bits (the inverse map only
/// produces 254-bit values), so all 256 bits of a representative look uniform.
///
/// <b>Timing.</b> The GF(2^255-19) arithmetic here uses <see cref="BigInteger"/> and is
/// <b>variable-time on purpose</b>. The private scalar itself only ever goes through
/// BouncyCastle's constant-time X25519 (<see cref="Crypto.PublicKeyFromPrivate"/>). Everything
/// done in BigInteger works on points derived from the result — the clean point P, P + [8]B
/// and the dirty point D = P + [c]·lop — and on c. All of these are computable by anyone from the
/// public dirty key that goes on the wire (P is D minus its low-order component, and that component,
/// hence c, is D's own torsion part), so timing can reveal nothing beyond the public key: in
/// particular nothing about the scalar modulo the group order, which is the actual secret. Keys
/// that fail to encode are discarded and never published. The only branch on the raw secret not in
/// Monocypher is the clamped-scalar-overflow case of <see cref="DirtyPublicKey"/>, taken with
/// probability 2^-252.</summary>
public static class Elligator2
{
    public const int Length = 32;

    /// <summary>p = 2^255 - 19.</summary>
    internal static readonly BigInteger P = (BigInteger.One << 255) - 19;

    /// <summary>Montgomery curve constant A of Curve25519.</summary>
    internal static readonly BigInteger A = 486662;

    /// <summary>sqrt(-1) = 2^((p-1)/4) mod p — the same constant as Monocypher's <c>sqrtm1</c>.</summary>
    internal static readonly BigInteger SqrtM1 = BigInteger.ModPow(2, (P - 1) / 4, P);

    /// <summary>Monocypher's <c>ufactor</c> = -sqrt(-1) * 2 (the non-square used is 2).</summary>
    private static readonly BigInteger UFactor = Mod(-SqrtM1 * 2);

    /// <summary>Monocypher's <c>A2</c> = A^2.</summary>
    private static readonly BigInteger A2 = Mod(A * A);

    /// <summary>Edwards25519 d = -121665 / 121666 (Monocypher's <c>d</c>).</summary>
    private static readonly BigInteger EdD = Mul(-121665, Invert(121666));

    /// <summary>Montgomery (u, v) of [c]·lop for c = 0..7, where lop is Monocypher's point of
    /// order 8 (<c>lop_x</c>, <c>lop_y</c>), mapped with <see cref="ToMontgomery"/>. Entry 0 (the
    /// neutral element) has no affine Montgomery form and is unused; entry 4 is (0, 0).</summary>
    private static readonly (BigInteger U, BigInteger V)[] LowOrderPoints = BuildLowOrderPoints();

    /// <summary>G = [8]B (B = the base point) in Montgomery form, with the same map.</summary>
    private static readonly (BigInteger U, BigInteger V) EightB = ToMontgomery(EdMulSmall(EdBase(), 8));

    /// <summary>1 / (2·v(G)), for the y-recovery in <see cref="DirtyPublicKey"/>.</summary>
    private static readonly BigInteger InvTwoV8B = Invert(Add(EightB.V, EightB.V));

    /// <summary>Direct map (Monocypher <c>crypto_elligator_map</c>): representative → u.
    /// Total: every 32-byte string decodes. The two most significant bits are ignored (they are
    /// random padding), so the remaining 254-bit value r is always canonical (r &lt; 2^254 &lt; p).
    /// Returns the u-coordinate as 32 canonical little-endian bytes.</summary>
    /// <exception cref="ArgumentException">The input is not exactly 32 bytes.</exception>
    public static byte[] Decode(ReadOnlySpan<byte> representative)
    {
        if (representative.Length != Length)
        {
            throw new ArgumentException($"Elligator2 representative must be {Length} bytes.", nameof(representative));
        }

        // Comments name Monocypher's variables; r1 = 2r^2, r2 = 1 + r1 (non-square = 2).
        var r = FromBytesMask2(representative);     // fe_frombytes_mask(r, hidden, 2)
        r = Sq(r);                                  // r  = r^2
        var t1 = Add(r, r);                         // t1 = 2r^2               (r1)
        var u = Add(t1, BigInteger.One);            // u  = 1 + 2r^2           (r2)
        var t2 = Sq(u);                             // t2 = r2^2
        var t3 = Mul(A2, t1);                       // t3 = A^2 * r1
        t3 = Sub(t3, t2);                           // t3 = A^2*r1 - r2^2
        t3 = Mul(t3, A);                            // t3 = (A^2*r1 - r2^2) * A
        t1 = Mul(t2, u);                            // t1 = r2^3
        t1 = Mul(t3, t1);                           // t1 = (A^2*r1 - r2^2) * A * r2^3
        bool isSquare = InvSqrt(t1, out t1);        // t1 = isr
        u = Mul(r, UFactor);                        // u  = ufactor * r^2      (e = -1)
        if (isSquare)
        {
            u = BigInteger.One;                     // u  = 1                  (e =  1)
        }
        t1 = Sq(t1);                                // t1 = isr^2
        u = Mul(u, A);
        u = Mul(u, t3);
        u = Mul(u, t2);
        u = Mul(u, t1);
        u = Neg(u);                                 // u  = -A * (A^2*r1 - r2^2) * A * r2^2 * isr^2 [* ufactor]
        return ToBytes(u);
    }

    /// <summary>Inverse map (Monocypher <c>crypto_elligator_rev</c>): u → representative.
    /// Only about half of all u-coordinates have one: a representative exists iff u ≠ −A and
    /// −2u(u + A) is a square (2 is the non-square). Whether it exists depends on u alone, never
    /// on the tweak, so callers retry with a fresh key pair until this returns true.
    ///
    /// The tweak should be a random byte. As in Monocypher, bit 0 is the sign of the point's
    /// v-coordinate (it picks r = sqrt(−u / (2(u + A))) when clear, r = sqrt(−(u + A) / (2u))
    /// when set; the non-negative root is always taken, so r &lt; 2^254), bits 1–5 are unused,
    /// and bits 6–7 become the representative's two most significant bits (random padding that
    /// <see cref="Decode"/> ignores). Like Monocypher's <c>fe_frombytes</c>, the most significant
    /// bit of <paramref name="u"/> is ignored and non-canonical values are reduced mod p.
    ///
    /// One deliberate difference from Monocypher's C code: u = −A is rejected (as the paper and
    /// Monocypher's reference <c>elligator.py</c> <c>can_curve_to_hash</c> do), whereas the C
    /// code returns the representative 0, which decodes to 0 rather than −A. No upstream vector
    /// covers that input. On success <c>Decode(representative)</c> returns u (reduced mod p).</summary>
    /// <param name="u">The Montgomery u-coordinate (an X25519 public key), 32 bytes little-endian.</param>
    /// <param name="tweak">Random byte: bit 0 = v sign, bits 6–7 = padding.</param>
    /// <param name="representative">Receives the 32-byte representative; zeroed when there is none.
    /// May overlap <paramref name="u"/>.</param>
    /// <returns>True if u has a representative; false otherwise.</returns>
    /// <exception cref="ArgumentException">A span is not exactly 32 bytes.</exception>
    public static bool TryEncode(ReadOnlySpan<byte> u, byte tweak, Span<byte> representative)
    {
        if (u.Length != Length)
        {
            throw new ArgumentException($"Elligator2 u-coordinate must be {Length} bytes.", nameof(u));
        }
        if (representative.Length != Length)
        {
            throw new ArgumentException($"Elligator2 representative must be {Length} bytes.", nameof(representative));
        }

        // Comments name Monocypher's variables. u is fully read before representative is written.
        var t1 = FromBytesMask1(u);                 // fe_frombytes(t1, public_key): t1 = u
        var t2 = Add(t1, A);                        // t2 = u + A
        var t3 = Mul(Mul(t1, t2), -2);              // t3 = -2u(u+A)
        bool isSquare = InvSqrt(t3, out t3);        // t3 = sqrt(-1 / (2u(u+A)))
        if (!isSquare || t2.IsZero)
        {
            representative.Clear();
            return false;
        }

        if ((tweak & 1) != 0)
        {
            t1 = t2;                                // multiply by u if v is positive, by u+A otherwise
        }
        t3 = Mul(t1, t3);
        if (IsNegative(t3))
        {
            t3 = Neg(t3);                           // fe_ccopy(t3, -t3, fe_isodd(2*t3))
        }
        ToBytes(t3).CopyTo(representative);
        representative[31] |= (byte)(tweak & 0xc0); // pad with two random bits
        return true;
    }

    /// <summary>Generate an ephemeral key pair whose public half travels as a representative
    /// (Monocypher <c>crypto_elligator_key_pair</c>): draw a random private key and tweak, take
    /// the dirty public key (<see cref="DirtyPublicKey"/>) and retry until it has a representative
    /// (about 2 tries on average; whether it does depends on the key alone, not on the tweak).
    /// The peer recovers the dirty public key with <see cref="Decode"/>; DH with it equals DH
    /// with <c>Pub</c>.</summary>
    /// <returns><c>Priv</c>: the X25519 private key (use with <see cref="Crypto.Dh"/>);
    /// <c>Pub</c>: the clean public key, <c>Crypto.PublicKeyFromPrivate(Priv)</c>, for
    /// diagnostics — it is not what goes on the wire; <c>Representative</c>: the 32 bytes to
    /// send.</returns>
    public static (byte[] Priv, byte[] Pub, byte[] Representative) GenerateHiddenKeyPair()
    {
        var representative = new byte[Length];
        Span<byte> tweak = stackalloc byte[1];
        while (true)
        {
            var priv = Crypto.GeneratePrivateKey();
            RandomNumberGenerator.Fill(tweak);
            var (dirty, clean) = DirtyAndCleanPublicKeys(priv);
            if (TryEncode(dirty, tweak[0], representative))
            {
                return (priv, clean, representative);
            }
            CryptographicOperations.ZeroMemory(priv);
        }
    }

    /// <summary>Dirty X25519 public key, the same u-coordinate as Monocypher's
    /// <c>crypto_x25519_dirty_fast</c> (and <c>crypto_x25519_dirty_small</c>): the Montgomery u
    /// of [clamp(k)]·B + [k mod 8]·lop. Equal to the clean public key when k mod 8 = 0.
    ///
    /// Monocypher adds lop in Edwards space, which needs the full point [clamp(k)]·B; X25519 only
    /// yields its u. Here the clean u(P) and u(P + G), G = [8]B, both come from BouncyCastle's
    /// constant-time X25519 (scalars clamp(k) and clamp(k) + 8), v(P) follows from them without a
    /// square root (Okeya–Sakurai y-recovery), and P + [c]·lop is a Montgomery chord addition.
    /// That is exactly the u-coordinate of Monocypher's Edwards sum, because the birational map
    /// is a group isomorphism and u does not depend on the sign convention of v.</summary>
    /// <param name="secretKey">32-byte raw X25519 private key (unclamped; its low 3 bits pick the
    /// low-order point).</param>
    /// <exception cref="ArgumentException">The key is not exactly 32 bytes.</exception>
    internal static byte[] DirtyPublicKey(ReadOnlySpan<byte> secretKey) => DirtyAndCleanPublicKeys(secretKey).Dirty;

    private static (byte[] Dirty, byte[] Clean) DirtyAndCleanPublicKeys(ReadOnlySpan<byte> secretKey)
    {
        if (secretKey.Length != Length)
        {
            throw new ArgumentException($"X25519 private key must be {Length} bytes.", nameof(secretKey));
        }

        // P = [clamp(k)]B, clean and constant-time.
        var cleanPub = Crypto.PublicKeyFromPrivate(secretKey);
        int cofactor = secretKey[0] & 7;

        // u(P + G) from the scalar clamp(k) + 8. The sum overflows the clamped range only when
        // bits 3..254 are all set (probability 2^-252); then use clamp(k) - 8 and -G instead.
        Span<byte> nextScalar = stackalloc byte[Length];
        secretKey.CopyTo(nextScalar);
        nextScalar[0] &= 0xf8;
        nextScalar[31] = (byte)((nextScalar[31] & 0x7f) | 0x40);
        bool plus = AddEight(nextScalar);
        if (!plus)
        {
            secretKey.CopyTo(nextScalar);
            nextScalar[0] &= 0xf8;
            nextScalar[31] = (byte)((nextScalar[31] & 0x7f) | 0x40);
            SubtractEight(nextScalar);
        }
        var nextPub = Crypto.PublicKeyFromPrivate(nextScalar);
        CryptographicOperations.ZeroMemory(nextScalar);

        var uP = FromBytesMask1(cleanPub);
        var uN = FromBytesMask1(nextPub);
        var uG = EightB.U;
        var vG = plus ? EightB.V : Neg(EightB.V);
        var invTwoVG = plus ? InvTwoV8B : Neg(InvTwoV8B);

        // Okeya–Sakurai: with N = P + G, chord addition gives
        // (u(N) + A + u(P) + u(G)) (u(P) - u(G))^2 = (v(P) - v(G))^2, so
        // 2 v(P) v(G) = v(P)^2 + v(G)^2 - (u(N) + A + u(P) + u(G)) (u(P) - u(G))^2.
        // u(P) != u(G): P = ±[8]B would need clamp(k) ≡ ±8 (mod L), impossible in [2^254, 2^255).
        // Computed for every cofactor (even 0, where it is unused) to keep the cost uniform.
        var vP2 = MontgomeryRhs(uP);
        var diff = Sub(uP, uG);
        var vP = Mul(Sub(Add(vP2, Sq(vG)), Mul(Add(Add(uN, A), Add(uP, uG)), Sq(diff))), invTwoVG);

        if (cofactor == 0)
        {
            return (cleanPub, cleanPub);
        }

        // D = P + T, T = [c]lop. u(T) != u(P) since P has prime order and T low order.
        var (uT, vT) = LowOrderPoints[cofactor];
        var lambda = Mul(Sub(vT, vP), Invert(Sub(uT, uP)));
        return (ToBytes(Sub(Sub(Sub(Sq(lambda), A), uP), uT)), cleanPub);
    }

    /// <summary>s += 8 on a 32-byte little-endian scalar; false if the result leaves the clamped
    /// range (bit 255 set), in which case s is garbage.</summary>
    private static bool AddEight(Span<byte> s)
    {
        int carry = 8;
        for (int i = 0; i < Length; i++)
        {
            carry += s[i];
            s[i] = (byte)carry;
            carry >>= 8;
        }
        return (s[31] & 0x80) == 0;
    }

    /// <summary>s -= 8 on a clamped 32-byte little-endian scalar (s ≥ 2^254, so no underflow
    /// and bit 254 stays set when s = 2^255 - 8).</summary>
    private static void SubtractEight(Span<byte> s)
    {
        int borrow = 8;
        for (int i = 0; i < Length; i++)
        {
            int x = s[i] - borrow;
            s[i] = (byte)x;
            borrow = x < 0 ? 1 : 0;
        }
    }

    /// <summary>u^3 + A u^2 + u, i.e. v^2 on the Montgomery curve v^2 = u^3 + A u^2 + u.</summary>
    private static BigInteger MontgomeryRhs(BigInteger u) => Mul(u, Add(Mul(u, Add(u, A)), BigInteger.One));

    // ---- Edwards25519 helpers (static tables only; public constants) ----

    /// <summary>Complete affine Edwards addition on -x^2 + y^2 = 1 + d x^2 y^2 (the formula of
    /// Monocypher's <c>elligator_scalarmult.py</c> <c>point_add2</c>).</summary>
    private static (BigInteger X, BigInteger Y) EdAdd((BigInteger X, BigInteger Y) a, (BigInteger X, BigInteger Y) b)
    {
        var t = Mul(Mul(Mul(EdD, a.X), Mul(b.X, a.Y)), b.Y);
        var x = Mul(Add(Mul(a.X, b.Y), Mul(b.X, a.Y)), Invert(Add(BigInteger.One, t)));
        var y = Mul(Add(Mul(a.Y, b.Y), Mul(a.X, b.X)), Invert(Sub(BigInteger.One, t)));
        return (x, y);
    }

    /// <summary>[n]p by repeated addition (small n only).</summary>
    private static (BigInteger X, BigInteger Y) EdMulSmall((BigInteger X, BigInteger Y) p, int n)
    {
        (BigInteger X, BigInteger Y) acc = (BigInteger.Zero, BigInteger.One);
        for (int i = 0; i < n; i++)
        {
            acc = EdAdd(acc, p);
        }
        return acc;
    }

    /// <summary>The Edwards base point: y = 4/5, x positive (as in <c>elligator_scalarmult.py</c>).</summary>
    private static (BigInteger X, BigInteger Y) EdBase()
    {
        var y = Mul(4, Invert(5));
        var y2 = Sq(y);
        return (SqrtOrThrow(Mul(Sub(y2, BigInteger.One), Invert(Add(BigInteger.One, Mul(EdD, y2))))), y);
    }

    /// <summary>Birational map Edwards (x, y) → Montgomery (u, v) = ((1+y)/(1-y), sqrt(-486664)·u/x),
    /// with the positive root. Any fixed choice of root gives a group isomorphism; u is unaffected.
    /// Undefined for x = 0 (the neutral element and the point of order 2).</summary>
    private static (BigInteger U, BigInteger V) ToMontgomery((BigInteger X, BigInteger Y) p)
    {
        var u = Mul(Add(BigInteger.One, p.Y), Invert(Sub(BigInteger.One, p.Y)));
        var v = Mul(Mul(SqrtOrThrow(Neg(A + 2)), u), Invert(p.X));
        return (u, v);
    }

    private static (BigInteger U, BigInteger V)[] BuildLowOrderPoints()
    {
        // Monocypher: lop_x = sqrt((sqrt(d + 1) + 1) / d), lop_y = -lop_x * sqrt(-1), positive roots.
        var lopX = SqrtOrThrow(Mul(Add(SqrtOrThrow(Add(EdD, BigInteger.One)), BigInteger.One), Invert(EdD)));
        var lop = (lopX, Neg(Mul(lopX, SqrtM1)));
        var table = new (BigInteger U, BigInteger V)[8];
        for (int c = 1; c < 8; c++)
        {
            table[c] = c == 4 ? (BigInteger.Zero, BigInteger.Zero) : ToMontgomery(EdMulSmall(lop, c));
        }
        return table;
    }

    private static BigInteger SqrtOrThrow(BigInteger x) =>
        Sqrt(x, out var root) ? root : throw new InvalidOperationException("Elligator2 constant is not a square.");

    // ---- GF(2^255-19) helpers (variable time; public values only) ----

    internal static BigInteger Mod(BigInteger x)
    {
        var m = x % P;
        return m.Sign < 0 ? m + P : m;
    }

    internal static BigInteger Add(BigInteger a, BigInteger b) => Mod(a + b);

    internal static BigInteger Sub(BigInteger a, BigInteger b) => Mod(a - b);

    internal static BigInteger Neg(BigInteger a) => Mod(-a);

    internal static BigInteger Mul(BigInteger a, BigInteger b) => Mod(a * b);

    internal static BigInteger Sq(BigInteger a) => Mod(a * a);

    /// <summary>1/x; 0 maps to 0. As Monocypher's <c>fe_invert</c>: 1/x = (1/sqrt(x^2))^2 * x
    /// (x^2 is a square, and the sign of its inverse root does not survive the squaring).</summary>
    internal static BigInteger Invert(BigInteger x)
    {
        x = Mod(x);
        InvSqrt(Sq(x), out var isr);
        return Mul(Sq(isr), x);
    }

    /// <summary>x^((p-5)/8) = x^(2^252 - 3), with the addition chain of Monocypher's
    /// <c>invsqrt</c> (254 squarings, 11 multiplications) — about twice as fast as
    /// <see cref="BigInteger.ModPow(BigInteger, BigInteger, BigInteger)"/> on 255-bit values.</summary>
    private static BigInteger Pow22523(BigInteger x)
    {
        var t0 = Sq(x);
        var t1 = Mul(x, SqN(t0, 2));
        t0 = Mul(t0, t1);
        t0 = Mul(t1, Sq(t0));                  // x^(2^5 - 1)
        t0 = Mul(SqN(t0, 5), t0);              // x^(2^10 - 1)
        t1 = Mul(SqN(t0, 10), t0);             // x^(2^20 - 1)
        t1 = Mul(SqN(t1, 20), t1);             // x^(2^40 - 1)
        t0 = Mul(SqN(t1, 10), t0);             // x^(2^50 - 1)
        t1 = Mul(SqN(t0, 50), t0);             // x^(2^100 - 1)
        t1 = Mul(SqN(t1, 100), t1);            // x^(2^200 - 1)
        t0 = Mul(SqN(t1, 50), t0);             // x^(2^250 - 1)
        return Mul(SqN(t0, 2), x);             // x^(2^252 - 3)
    }

    private static BigInteger SqN(BigInteger x, int n)
    {
        for (int i = 0; i < n; i++)
        {
            x = Sq(x);
        }
        return x;
    }

    /// <summary>Legendre symbol test: true iff x is a square (zero counts as a square, as in
    /// Monocypher's <c>invsqrt</c> return value).</summary>
    internal static bool IsSquare(BigInteger x)
    {
        var chi = BigInteger.ModPow(Mod(x), (P - 1) / 2, P);
        return !chi.Equals(P - 1);
    }

    /// <summary>Monocypher's "negative": x is negative iff 2x mod p is odd, i.e. x &gt; (p-1)/2.
    /// Elligator representatives are always chosen positive, so they fit in 254 bits.</summary>
    internal static bool IsNegative(BigInteger x) => !Mod(x * 2).IsEven;

    /// <summary>Inverse square root, exactly as Monocypher's <c>invsqrt</c>. Returns true iff x
    /// is a square (zero included). On return <paramref name="isr"/> is sqrt(1/x) if x is a
    /// non-zero square, sqrt(sqrt(-1)/x) if x is not a square, 0 if x is zero. The sign of the
    /// root is not normalised (same as upstream).</summary>
    internal static bool InvSqrt(BigInteger x, out BigInteger isr)
    {
        x = Mod(x);
        var t0 = Pow22523(x);                           // t0 = x^((p-5)/8)
        var quartic = Mul(Sq(t0), x);                   // quartic = x^((p-1)/4)

        bool z0 = x.IsZero;
        bool p1 = quartic.IsOne;
        bool m1 = quartic.Equals(P - 1);
        bool ms = quartic.Equals(Neg(SqrtM1));

        // if quartic == -1 or -sqrt(-1) then isr = t0 * sqrt(-1) else isr = t0
        isr = m1 || ms ? Mul(t0, SqrtM1) : t0;
        return p1 || m1 || z0;
    }

    /// <summary>Square root with the canonical positive root (in [0, (p-1)/2], see
    /// <see cref="IsNegative"/>). Returns false (and root = 0) if x is not a square.</summary>
    internal static bool Sqrt(BigInteger x, out BigInteger root)
    {
        x = Mod(x);
        if (!InvSqrt(x, out var isr))
        {
            root = BigInteger.Zero;
            return false;
        }
        root = Mul(x, isr);                             // x * (±1/sqrt(x)) = ±sqrt(x)
        if (IsNegative(root))
        {
            root = Neg(root);
        }
        return true;
    }

    /// <summary>Little-endian load of the low 254 bits (Monocypher <c>fe_frombytes_mask(.., 2)</c>):
    /// the top 2 bits are ignored, so the value is always below p and needs no reduction.</summary>
    internal static BigInteger FromBytesMask2(ReadOnlySpan<byte> s)
    {
        Span<byte> buf = stackalloc byte[Length];
        s.CopyTo(buf);
        buf[31] &= 0x3f;
        return new BigInteger(buf, isUnsigned: true, isBigEndian: false);
    }

    /// <summary>Little-endian load of the low 255 bits, reduced mod p (Monocypher <c>fe_frombytes</c>,
    /// which ignores the most significant bit and accepts non-canonical values).</summary>
    internal static BigInteger FromBytesMask1(ReadOnlySpan<byte> s)
    {
        Span<byte> buf = stackalloc byte[Length];
        s.CopyTo(buf);
        buf[31] &= 0x7f;
        return Mod(new BigInteger(buf, isUnsigned: true, isBigEndian: false));
    }

    /// <summary>Canonical (fully reduced) 32-byte little-endian encoding (Monocypher <c>fe_tobytes</c>).</summary>
    internal static byte[] ToBytes(BigInteger x)
    {
        var output = new byte[Length];
        Mod(x).TryWriteBytes(output, out _, isUnsigned: true, isBigEndian: false);
        return output;
    }
}
