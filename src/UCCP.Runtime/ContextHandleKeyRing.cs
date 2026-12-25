using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace UCCP.Runtime.Security
{
    /// <summary>
    /// Supplies the HMAC keys used to sign and verify context handles.
    /// When <see cref="CurrentKeyId"/> is null or empty the engine emits the legacy v1 handle format
    /// (<c>ctx_hnd:{tenant}:{id}:{mac}</c>); otherwise it emits <c>ctx_hnd:v2:{kid}:{payload}.{mac}</c>.
    /// </summary>
    public interface IContextHandleKeyRing
    {
        /// <summary>Identifier of the signing key. Null or empty selects the legacy v1 handle format.</summary>
        string CurrentKeyId { get; }

        /// <summary>Key used to sign newly issued handles.</summary>
        byte[] GetSigningKey();

        /// <summary>Resolves the key for a v2 handle key identifier. Returns false for unknown or retired identifiers.</summary>
        bool TryGetVerificationKey(string keyId, out byte[] key);

        /// <summary>Keys accepted when verifying legacy v1 handles. An empty list rejects every v1 handle.</summary>
        IReadOnlyList<byte[]> GetLegacyVerificationKeys();
    }

    /// <summary>A named HMAC key participating in a <see cref="RotatingKeyRing"/>.</summary>
    public sealed class ContextHandleKey
    {
        private static readonly Regex KeyIdPattern = new Regex("^[A-Za-z0-9_-]{1,32}$", RegexOptions.CultureInvariant);

        /// <summary>Minimum key length in bytes for rotating keys.</summary>
        public const int MinimumKeyBytes = 16;

        public ContextHandleKey(string keyId, string secret, DateTime? notAfterUtc = null)
            : this(keyId, secret == null ? null : Encoding.UTF8.GetBytes(secret), notAfterUtc)
        {
        }

        public ContextHandleKey(string keyId, byte[] secret, DateTime? notAfterUtc = null)
        {
            if (!IsValidKeyId(keyId))
            {
                throw new ArgumentException("Key identifier must match ^[A-Za-z0-9_-]{1,32}$.", nameof(keyId));
            }

            if (secret == null || secret.Length < MinimumKeyBytes)
            {
                throw new ArgumentException($"Context handle keys must contain at least {MinimumKeyBytes} bytes.", nameof(secret));
            }

            KeyId = keyId;
            Secret = (byte[])secret.Clone();
            NotAfterUtc = notAfterUtc;
        }

        public string KeyId { get; }

        internal byte[] Secret { get; }

        /// <summary>End of the verification window for a previous key. Null means no expiry.</summary>
        public DateTime? NotAfterUtc { get; }

        /// <summary>True when <paramref name="keyId"/> is a syntactically valid key identifier.</summary>
        public static bool IsValidKeyId(string keyId)
        {
            return !string.IsNullOrEmpty(keyId) && KeyIdPattern.IsMatch(keyId);
        }
    }

    /// <summary>
    /// Key ring wrapping a single secret. This is the default and keeps the v2.0 behavior: handles are emitted in
    /// the legacy v1 format unless a key identifier is supplied.
    /// </summary>
    public sealed class StaticKeyRing : IContextHandleKeyRing
    {
        private readonly byte[] _secret;
        private readonly string _keyId;
        private readonly IReadOnlyList<byte[]> _legacyKeys;

        /// <summary>Wraps the UTF-8 bytes of <paramref name="secret"/> (v2.0-compatible derivation).</summary>
        public StaticKeyRing(string secret)
            : this(Encoding.UTF8.GetBytes(RequireSecret(secret)), null)
        {
        }

        /// <summary>Wraps <paramref name="secret"/>. A non-empty <paramref name="keyId"/> switches emission to the v2 format.</summary>
        public StaticKeyRing(byte[] secret, string keyId = null)
        {
            if (secret == null || secret.Length == 0) throw new ArgumentException("Secret must not be empty.", nameof(secret));
            if (!string.IsNullOrEmpty(keyId) && !ContextHandleKey.IsValidKeyId(keyId))
            {
                throw new ArgumentException("Key identifier must match ^[A-Za-z0-9_-]{1,32}$.", nameof(keyId));
            }

            _secret = (byte[])secret.Clone();
            _keyId = string.IsNullOrEmpty(keyId) ? null : keyId;
            _legacyKeys = new[] { _secret };
        }

        /// <summary>Creates a ring around a random 256-bit per-instance secret.</summary>
        public static StaticKeyRing CreateRandom()
        {
            var secret = new byte[32];
            using (var rng = RandomNumberGenerator.Create())
            {
                rng.GetBytes(secret);
            }

            return new StaticKeyRing(secret);
        }

        public string CurrentKeyId
        {
            get { return _keyId; }
        }

        public byte[] GetSigningKey()
        {
            return _secret;
        }

        public bool TryGetVerificationKey(string keyId, out byte[] key)
        {
            if (_keyId != null && string.Equals(keyId, _keyId, StringComparison.Ordinal))
            {
                key = _secret;
                return true;
            }

            key = null;
            return false;
        }

        public IReadOnlyList<byte[]> GetLegacyVerificationKeys()
        {
            return _legacyKeys;
        }

        private static string RequireSecret(string secret)
        {
            if (string.IsNullOrEmpty(secret)) throw new ArgumentException("Secret must not be empty.", nameof(secret));
            return secret;
        }
    }

    /// <summary>
    /// Key ring supporting zero-downtime rotation: the current key signs every new handle, while previous keys keep
    /// verifying already issued handles until their <see cref="ContextHandleKey.NotAfterUtc"/> passes.
    /// </summary>
    public sealed class RotatingKeyRing : IContextHandleKeyRing
    {
        private readonly ContextHandleKey _current;
        private readonly Dictionary<string, ContextHandleKey> _keys;
        private readonly Func<DateTime> _utcNow;

        public RotatingKeyRing(ContextHandleKey current, IEnumerable<ContextHandleKey> previous = null, Func<DateTime> utcNow = null)
        {
            _current = current ?? throw new ArgumentNullException(nameof(current));
            _utcNow = utcNow ?? (() => DateTime.UtcNow);
            _keys = new Dictionary<string, ContextHandleKey>(StringComparer.Ordinal) { { current.KeyId, current } };

            foreach (var key in (previous ?? Enumerable.Empty<ContextHandleKey>()).Where(k => k != null))
            {
                if (_keys.ContainsKey(key.KeyId))
                {
                    throw new ArgumentException($"Duplicate context handle key identifier '{key.KeyId}'.", nameof(previous));
                }

                _keys.Add(key.KeyId, key);
            }
        }

        /// <summary>When true (default) legacy v1 handles verify against every key inside its window.</summary>
        public bool AcceptLegacyHandles { get; set; } = true;

        public string CurrentKeyId
        {
            get { return _current.KeyId; }
        }

        public byte[] GetSigningKey()
        {
            return _current.Secret;
        }

        public bool TryGetVerificationKey(string keyId, out byte[] key)
        {
            key = null;
            if (string.IsNullOrEmpty(keyId)) return false;

            ContextHandleKey entry;
            if (!_keys.TryGetValue(keyId, out entry) || !IsWithinWindow(entry)) return false;

            key = entry.Secret;
            return true;
        }

        public IReadOnlyList<byte[]> GetLegacyVerificationKeys()
        {
            if (!AcceptLegacyHandles) return Array.Empty<byte[]>();
            return _keys.Values.Where(IsWithinWindow).Select(k => k.Secret).ToList();
        }

        private bool IsWithinWindow(ContextHandleKey key)
        {
            if (ReferenceEquals(key, _current)) return true;
            return !key.NotAfterUtc.HasValue || _utcNow() <= key.NotAfterUtc.Value;
        }
    }
}
