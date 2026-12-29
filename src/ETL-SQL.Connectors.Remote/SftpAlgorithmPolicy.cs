using System;
using System.Collections.Generic;
using System.Linq;
using ETL_SQL.Connectors.Shared;
using ETL_SQL.Core.Common.Exceptions;
using Renci.SshNet;
using Renci.SshNet.Security;

namespace ETL_SQL.Connectors
{
    /// <summary>
    /// Which SSH algorithms a connection offers (#289). By default the ones built on SHA-1 or CBC mode are left
    /// out; the library's order, post-quantum key exchange first, is kept.
    /// </summary>
    /// <param name="Legacy"><c>LEGACY_ALGORITHMS</c>: offer everything the library has.</param>
    /// <param name="RequirePostQuantum"><c>REQUIRE_PQ_KEX</c>: offer only post-quantum hybrid key exchange.</param>
    internal sealed record SftpAlgorithmPolicy(bool Legacy = false, bool RequirePostQuantum = false)
    {
        public static SftpAlgorithmPolicy FromOptions(IReadOnlyDictionary<string, string>? options) =>
            new(Switch(options, "LEGACY_ALGORITHMS"), Switch(options, "REQUIRE_PQ_KEX"));

        /// <summary>Why the server may have refused to agree on algorithms, and what to do about it.</summary>
        public string NegotiationHint => RequirePostQuantum
            ? "The server and ETL-SQL share no algorithms. REQUIRE_PQ_KEX = ON needs a server with post-quantum key exchange (mlkem768x25519 or sntrup761x25519, OpenSSH 8.5 or later)."
            : Legacy
                ? "The server and ETL-SQL share no algorithms, even with LEGACY_ALGORITHMS = ON."
                : "The server and ETL-SQL share no algorithms. It may offer only outdated ones (SHA-1 or CBC). Update the server, or set LEGACY_ALGORITHMS = ON to accept them.";

        public void ApplyTo(Renci.SshNet.ConnectionInfo info)
        {
            if (!Legacy)
            {
                Remove(info.KeyExchangeAlgorithms, IsLegacy);
                Remove(info.HostKeyAlgorithms, IsLegacy);
                Remove(info.Encryptions, IsLegacy);
                Remove(info.HmacAlgorithms, IsLegacy);
            }
            if (RequirePostQuantum)
                Remove(info.KeyExchangeAlgorithms, name => !IsPostQuantum(name));
        }

        /// <summary>The key without its SHA-1 signature, which a server could otherwise ask for.</summary>
        public IPrivateKeySource Restrict(IPrivateKeySource key) => Legacy ? key : new RestrictedKey(key);

        // COMPAT_BREAK: 0.24 — SHA-1 and CBC algorithms used to be offered to every server.
        private static bool IsLegacy(string name) =>
            name.EndsWith("-sha1", StringComparison.Ordinal) || name.StartsWith("hmac-sha1", StringComparison.Ordinal)
            || name.EndsWith("-cbc", StringComparison.Ordinal) || name.StartsWith("ssh-rsa", StringComparison.Ordinal);

        private static bool IsPostQuantum(string name) =>
            name.StartsWith("mlkem", StringComparison.Ordinal) || name.StartsWith("sntrup", StringComparison.Ordinal);

        private static void Remove<T>(IDictionary<string, T> algorithms, Func<string, bool> unwanted)
        {
            foreach (var name in algorithms.Keys.Where(unwanted).ToList())
                algorithms.Remove(name);
        }

        /// <summary>A security setting with a misspelt value must not quietly mean "off".</summary>
        private static bool Switch(IReadOnlyDictionary<string, string>? options, string name)
        {
            if (options == null || !options.TryGetValue(name, out var value) || string.IsNullOrWhiteSpace(value)) return false;
            if (ConnectorOptionValues.IsTrue(value)) return true;
            if (value.Trim().ToUpperInvariant() is "OFF" or "FALSE" or "NO" or "0") return false;
            throw new ExecutionException($"SFTP option {name} must be ON or OFF.");
        }

        private sealed class RestrictedKey(IPrivateKeySource inner) : IPrivateKeySource, IDisposable
        {
            public IReadOnlyCollection<HostAlgorithm> HostKeyAlgorithms { get; } =
                inner.HostKeyAlgorithms.Where(a => !IsLegacy(a.Name)).ToList();

            public void Dispose() => (inner as IDisposable)?.Dispose();
        }
    }
}
