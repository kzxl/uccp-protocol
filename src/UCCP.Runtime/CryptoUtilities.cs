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

        /// <summary>
        /// Decodes unpadded base64url text. Returns false (never throws) for null, empty or malformed input.
        /// </summary>
        public static bool TryFromBase64Url(string text, out byte[] data)
        {
            data = null;
            if (string.IsNullOrEmpty(text) || text.Length % 4 == 1) return false;

            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                bool valid = (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-' || c == '_';
                if (!valid) return false;
            }

            var padded = text.Replace('-', '+').Replace('_', '/');
            switch (padded.Length % 4)
            {
                case 2: padded += "=="; break;
                case 3: padded += "="; break;
            }

            try
            {
                data = Convert.FromBase64String(padded);
                return true;
            }
            catch (FormatException)
            {
                data = null;
                return false;
            }
        }

        /// <summary>Encodes bytes as lowercase hexadecimal text.</summary>
        public static string ToLowerHex(byte[] data)
        {
            if (data == null) throw new ArgumentNullException(nameof(data));

            var chars = new char[data.Length * 2];
            for (int i = 0; i < data.Length; i++)
            {
                int high = data[i] >> 4;
                int low = data[i] & 0xF;
                chars[i * 2] = (char)(high < 10 ? '0' + high : 'a' + high - 10);
                chars[(i * 2) + 1] = (char)(low < 10 ? '0' + low : 'a' + low - 10);
            }

            return new string(chars);
        }

        /// <summary>Lowercase hexadecimal SHA-256 digest of the UTF-8 bytes of <paramref name="text"/>.</summary>
        public static string Sha256Hex(string text)
        {
            if (text == null) throw new ArgumentNullException(nameof(text));

            using (var sha = System.Security.Cryptography.SHA256.Create())
            {
                return ToLowerHex(sha.ComputeHash(Encoding.UTF8.GetBytes(text)));
            }
        }
    }
}
