using System;
using System.Runtime.CompilerServices;
using System.Text;

namespace UCCP.Runtime.Security
{
    /// <summary>netstandard2.0-safe cryptographic helpers.</summary>
    public static class CryptoUtilities
    {
        /// <summary>
        /// Compares two byte arrays in time that depends only on the length of <paramref name="expected"/>,
        /// never on where the first mismatch occurs. Signature lengths are public, so a length mismatch is
        /// folded into the accumulator rather than returned early.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
        public static bool FixedTimeEquals(byte[] expected, byte[] actual)
        {
            if (expected == null || actual == null) return false;

            int diff = expected.Length ^ actual.Length;
            for (int i = 0; i < expected.Length; i++)
            {
                byte other = i < actual.Length ? actual[i] : (byte)~expected[i];
                diff |= expected[i] ^ other;
            }

            return diff == 0;
        }

        /// <summary>Constant-time comparison of two strings using their UTF-8 bytes.</summary>
        public static bool FixedTimeEquals(string expected, string actual)
        {
            if (expected == null || actual == null) return false;
            return FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(actual));
        }

        /// <summary>Encodes bytes as unpadded base64url (RFC 4648 section 5).</summary>
        public static string ToBase64Url(byte[] data)
        {
            if (data == null) throw new ArgumentNullException(nameof(data));
            return Convert.ToBase64String(data).Replace('+', '-').Replace('/', '_').TrimEnd('=');
        }
    }
}
