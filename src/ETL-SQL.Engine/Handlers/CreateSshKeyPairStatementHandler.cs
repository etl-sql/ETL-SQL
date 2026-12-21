using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading.Tasks;
using ETL_SQL.Common;
using ETL_SQL.Core;
using ETL_SQL.Core.Common.Exceptions;
using ETL_SQL.Core.Data;
using ETL_SQL.Core.Governance;
using ETL_SQL.Data;

namespace ETL_SQL.Engine.Handlers;
/// <summary>
/// Handles the CREATE SSH_KEY_PAIR statement, generating cryptographic key pairs for secure file operations.
/// Supports RSA (4096 bits by default, at least 3072) and ECDSA (P-256, P-384, P-521), with optional
/// passphrase protection for the private key. Ed25519 is not supported.
/// </summary>
public class CreateSshKeyPairStatementHandler : IStatementHandler
{
    private readonly ILogger _logger;
    public Type SupportedStatementType => typeof(CreateSshKeyPairStatement);

    public CreateSshKeyPairStatementHandler(ILogger logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// Executes the key generation logic.
    /// </summary>
    public async Task Execute(Statement statement, IExecutionContext context)
    {
        var stmt = (CreateSshKeyPairStatement)statement;

        var pathVal = (await context.EvaluateOperand(stmt.Path, new Row()))?.ToString();
        if (string.IsNullOrEmpty(pathVal)) throw new ExecutionException("Path must be specified for CREATE SSH_KEY_PAIR.");

        string path = new FileSystemPolicyAuthorizer(context.SecurityService)
            .Authorize(context, context.ResolvePath(pathVal), FileSystemAccessKind.Write, validateFileType: false)
            .CanonicalPath;

        if (context.IsWhatIf)
        {
            _logger.WriteLine($"WHAT IF: Would generate SSH key pair at {path}", ConsoleColor.Yellow);
            return;
        }

        if (!Directory.Exists(path)) Directory.CreateDirectory(path);

        int? requestedBits = null;
        if (stmt.Bits != null)
        {
            var bitsVal = await context.EvaluateOperand(stmt.Bits, new Row());
            if (bitsVal != null) requestedBits = Convert.ToInt32(bitsVal);
        }
        bool overwrite = stmt.Overwrite != null && await KeyPairOptions.EvaluateOnOffAsync(stmt.Overwrite, context);

        string algorithm = "RSA";
        if (stmt.Algorithm != null)
        {
            algorithm = (await context.EvaluateOperand(stmt.Algorithm, new Row()))?.ToString()?.ToUpperInvariant() ?? "RSA";
        }

        string? passphrase = null;
        if (stmt.Passphrase != null)
        {
            passphrase = (await context.EvaluateValue(stmt.Passphrase, new Row(), decryptSensitive: true))?.ToString();
        }

        string? comment = null;
        if (stmt.Comment != null)
        {
            comment = (await context.EvaluateOperand(stmt.Comment, new Row()))?.ToString();
        }

        _logger.WriteLine($"Generating SSH key pair ({algorithm}) at {path}...");

        string privateKeyFile;
        string publicKeyFile;
        string privateKeyPem;
        string publicKeyPem;

        switch (algorithm)
        {
            case "RSA":
                var rsaBits = KeyStrengthPolicy.RequireGeneratedRsaBits(requestedBits, "CREATE SSH_KEY_PAIR");
                privateKeyFile = Path.Combine(path, "id_rsa");
                publicKeyFile = privateKeyFile + ".pub";
                KeyStrengthPolicy.RequireKeyFilesAbsent(overwrite, "CREATE SSH_KEY_PAIR", privateKeyFile, publicKeyFile);
                using (var rsa = RSA.Create(rsaBits))
                {

                    if (string.IsNullOrEmpty(passphrase))
                    {
                        privateKeyPem = rsa.ExportPkcs8PrivateKeyPem();
                    }
                    else
                    {
                        privateKeyPem = rsa.ExportEncryptedPkcs8PrivateKeyPem(passphrase, new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 100000));
                    }
                    publicKeyPem = rsa.ExportSubjectPublicKeyInfoPem();
                }
                break;

            case "ECDSA":
                var bits = requestedBits ?? 256;
                var curve = bits switch
                {
                    384 => ECCurve.NamedCurves.nistP384,
                    521 => ECCurve.NamedCurves.nistP521,
                    _ => ECCurve.NamedCurves.nistP256
                };
                privateKeyFile = Path.Combine(path, $"id_ecdsa_{bits}");
                publicKeyFile = privateKeyFile + ".pub";
                KeyStrengthPolicy.RequireKeyFilesAbsent(overwrite, "CREATE SSH_KEY_PAIR", privateKeyFile, publicKeyFile);
                using (var ecdsa = ECDsa.Create(curve))
                {

                    if (string.IsNullOrEmpty(passphrase))
                    {
                        privateKeyPem = ecdsa.ExportPkcs8PrivateKeyPem();
                    }
                    else
                    {
                        privateKeyPem = ecdsa.ExportEncryptedPkcs8PrivateKeyPem(passphrase, new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 100000));
                    }
                    publicKeyPem = ecdsa.ExportSubjectPublicKeyInfoPem();
                }
                break;

            default:
                throw new ExecutionException($"Unsupported SSH key algorithm: {algorithm}. Supported: RSA, ECDSA.");
        }

        // Owner-only, never silently replacing an existing key (TODO CR03).
        await KeyStrengthPolicy.WritePrivateKeyAsync(privateKeyFile, privateKeyPem, overwrite);
        await KeyStrengthPolicy.WritePublicKeyAsync(publicKeyFile, publicKeyPem, overwrite);
        if (string.IsNullOrEmpty(passphrase))
            _logger.Warning(KeyStrengthPolicy.NoPassphraseWarning(privateKeyFile));

        _logger.WriteLine($"SSH key pair generated successfully.");
        _logger.Debug("Private key saved to: {PrivateKeyFile}", privateKeyFile);
        _logger.Debug("Public key saved to: {PublicKeyFile}", publicKeyFile);
    }
}
