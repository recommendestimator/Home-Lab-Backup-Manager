using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace HomeLabBackupManager.Services.Secrets;

/// <summary>
///     Classifies outcomes from reading or probing secrets in the <c>pass</c> store.
/// </summary>
public enum SecretReadStatus
{
    Success,
    NotFound,
    GpgLocked,
    PassNotInitialized,
    Error
}

/// <summary>
///     Result of attempting to read a secret entry from <c>pass</c>.
/// </summary>
public record SecretReadResult(SecretReadStatus Status, string? Value = null, string? ErrorMessage = null);

/// <summary>
///     Availability and version probe result for an external CLI dependency.
/// </summary>
public record ToolCheck(string Name, bool IsAvailable, string? PathOrVersion, string? Error = null);

/// <summary>
///     Summary of a secret GPG key and its optional encryption subkey keygrip.
/// </summary>
public record GpgKeyInfo(string Fingerprint, string UserId, string? EncryptionKeygrip);

/// <summary>
///     Snapshot of required CLI tools, <c>pass</c> initialization state, GPG keys, and a non-interactive read probe.
/// </summary>
public record SystemHealthReport
(
    List<ToolCheck> Tools,
    bool IsPassInitialized,
    string? PassGpgId,
    List<GpgKeyInfo> SecretGpgKeys,
    SecretReadStatus ProbeStatus,
    string? ProbeMessage
);

/// <summary>
///     Manages secrets in a GPG-backed <c>pass</c> store and checks host CLI/GPG readiness for background jobs.
/// </summary>
public partial class PassSecretService
{
    // Prevent visually ambiguous characters (0, O, l, I, 1) from appearing in the generated secrets.
    private const string PasswordAlphabet = "abcdefghijkmnopqrstuvwxyzABCDEFGHJKLMNPQRSTUVWXYZ23456789!@#$%^&*-_=+";

    [GeneratedRegex(@"^[a-zA-Z0-9._/\-]+$")]
    private static partial Regex ValidEntryPathRegex();

    /// <summary>
    ///     Builds a <c>PATH</c> string that prioritizes user/system CLI locations for daemonized hosts.
    /// </summary>
    public static string BuildRuntimePath()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var current = Environment.GetEnvironmentVariable("PATH") ?? "/usr/local/bin:/usr/bin:/bin";
        var localBin = Path.Combine(home, ".local", "bin");
        return $"{localBin}:/usr/local/bin:/usr/bin:/bin:{current}";
    }

    /// <summary>
    ///     Resolves the active <c>pass</c> store directory from <c>PASSWORD_STORE_DIR</c> or <c>~/.password-store</c>.
    /// </summary>
    public static string GetPasswordStoreDirectory()
    {
        var overrideDir = Environment.GetEnvironmentVariable("PASSWORD_STORE_DIR");
        if (!string.IsNullOrWhiteSpace(overrideDir))
            return overrideDir;

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(home, ".password-store");
    }

    /// <summary>
    ///     Checks whether a relative <c>pass</c> entry path is safe from traversal and invalid characters.
    /// </summary>
    public bool IsValidEntryPath(string entryPath) =>
        !string.IsNullOrWhiteSpace(entryPath)
        && ValidEntryPathRegex().IsMatch(entryPath)
        && !entryPath.StartsWith('/')
        && !entryPath.Contains("..");

    /// <summary>
    ///     Checks if a valid entry's encrypted <c>.gpg</c> file exists in the password store.
    /// </summary>
    public bool EntryExists(string entryPath)
    {
        if (!IsValidEntryPath(entryPath))
            return false;

        var gpgFile = Path.Combine(GetPasswordStoreDirectory(), $"{entryPath}.gpg");
        return File.Exists(gpgFile);
    }

    /// <summary>
    ///     Generates a cryptographically random password using <see cref="RandomNumberGenerator"/>.
    /// </summary>
    public string GenerateRandomPassword(int length = 40)
    {
        Span<char> chars = stackalloc char[length];
        for (var i = 0; i < length; i++)
        {
            chars[i] = PasswordAlphabet[RandomNumberGenerator.GetInt32(PasswordAlphabet.Length)];
        }
        return new string(chars);
    }

    /// <summary>
    /// Checks required tools, <c>pass</c> store metadata, GPG secret keys, and non-interactive decryption readiness.
    /// </summary>
    /// <param name="probePassEntry">Optional entry used to verify headless <c>pass</c> decryption.</param>
    /// <param name="ct">Cancellation token forwarded to tool and secret probes.</param>
    public async Task<SystemHealthReport> GetSystemHealthAsync
    (
        string? probePassEntry = "rclone/config-pass",
        CancellationToken ct = default
    )
    {
        var tools = new List<ToolCheck>
        {
            await CheckToolAsync("restic", ["version"], ct),
            await CheckToolAsync("rclone", ["version"], ct),
            await CheckToolAsync("gpg", ["--version"], ct),
            await CheckToolAsync("pass", ["version"], ct)
        };

        var gpgIdFile = Path.Combine(GetPasswordStoreDirectory(), ".gpg-id");
        var isPassInitialized = File.Exists(gpgIdFile);
        var passGpgId = isPassInitialized
            ? (await File.ReadAllTextAsync(gpgIdFile, ct)).Trim()
            : null;

        var keys = await ListSecretGpgKeysAsync(ct);

        SecretReadStatus probeStatus;
        string? probeMessage;

        if (!isPassInitialized)
        {
            probeStatus = SecretReadStatus.PassNotInitialized;
            probeMessage = "Password store (~/.password-store) is not initialized yet.";
        }
        else if (!string.IsNullOrWhiteSpace(probePassEntry) && EntryExists(probePassEntry))
        {
            var probe = await GetSecretAsync(probePassEntry, ct);
            probeStatus = probe.Status;
            probeMessage = probe.Status switch
            {
                SecretReadStatus.Success => $"Successfully decrypted '{probePassEntry}' non-interactively.",
                SecretReadStatus.GpgLocked => "GPG key is passphrase-protected and currently locked in gpg-agent.",
                _ => probe.ErrorMessage
            };
        }
        else
        {
            probeStatus = SecretReadStatus.NotFound;
            probeMessage = $"Pass is initialized, but probe entry '{probePassEntry}' does not exist yet.";
        }

        return new SystemHealthReport(tools, isPassInitialized, passGpgId, keys, probeStatus, probeMessage);
    }

    /// <summary>
    ///     Decrypts and returns the first line of a <c>pass</c> entry without interactive TTY prompts.
    /// </summary>
    /// <returns>A <see cref="SecretReadResult"/> distinguishing missing stores, locked GPG keys, and other errors.</returns>
    public async Task<SecretReadResult> GetSecretAsync(string entryPath, CancellationToken ct = default)
    {
        if (!IsValidEntryPath(entryPath))
            return new(SecretReadStatus.Error, ErrorMessage: "Invalid pass entry path.");

        if (!File.Exists(Path.Combine(GetPasswordStoreDirectory(), ".gpg-id")))
            return new(SecretReadStatus.PassNotInitialized, ErrorMessage: "pass is not initialized.");

        if (!EntryExists(entryPath))
            return new(SecretReadStatus.NotFound, ErrorMessage: $"Pass entry '{entryPath}' does not exist.");

        // Loopback pinentry avoids hanging background services when gpg-agent has no cached passphrase.
        var (exitCode, stdout, stderr) = await RunAsync(
            "pass",
            ["show", entryPath],
            envOverrides: new Dictionary<string, string>
            {
                ["PASSWORD_STORE_GPG_OPTS"] = "--batch --no-tty --pinentry-mode loopback"
            },
            ct: ct);

        if (exitCode == 0)
        {
            var firstLine = stdout.Split('\n', StringSplitOptions.None)[0].TrimEnd('\r');
            return new(SecretReadStatus.Success, Value: firstLine);
        }

        if (stderr.Contains("No passphrase", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("Pinentry", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("No secret key", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("decryption failed", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("Inappropriate ioctl", StringComparison.OrdinalIgnoreCase))
        {
            return new(SecretReadStatus.GpgLocked, ErrorMessage: stderr.Trim());
        }

        return new(SecretReadStatus.Error, ErrorMessage: string.IsNullOrWhiteSpace(stderr) ? stdout.Trim() : stderr.Trim());
    }

    /// <summary>
    /// Creates or overwrites a multiline <c>pass</c> entry by piping the secret over <c>stdin</c>.
    /// </summary>
    public async Task<(bool Success, string Message)> SetSecretAsync
    (
        string entryPath,
        string secret,
        CancellationToken ct = default
    )
    {
        if (!IsValidEntryPath(entryPath))
            return (false, "Invalid pass entry path. Use only letters, numbers, '/', '.', '_', and '-'.");

        if (string.IsNullOrWhiteSpace(secret))
            return (false, "Secret value cannot be empty.");

        // Pipe via stdin so the secret never appears in process arguments
        var (exitCode, stdout, stderr) = await RunAsync(
            "pass",
            ["insert", "-m", "-f", entryPath],
            stdinInput: secret + "\n",
            envOverrides: new Dictionary<string, string>
            {
                ["PASSWORD_STORE_GPG_OPTS"] = "--batch --no-tty"
            },
            ct: ct);

        return exitCode == 0
            ? (true, $"Saved secret to pass at '{entryPath}'.")
            : (false, string.IsNullOrWhiteSpace(stderr) ? stdout.Trim() : stderr.Trim());
    }

    /// <summary>
    ///     Initializes the <c>pass</c> store for the given GPG key ID or fingerprint.
    /// </summary>
    public async Task<(bool Success, string Message)> InitializePassAsync
    (
        string gpgKeyId,
        CancellationToken ct = default
    )
    {
        if (string.IsNullOrWhiteSpace(gpgKeyId))
            return (false, "GPG key fingerprint or ID is required.");

        var (exitCode, stdout, stderr) = await RunAsync("pass", ["init", gpgKeyId.Trim()], ct: ct);
        return exitCode == 0
            ? (true, stdout.Trim())
            : (false, string.IsNullOrWhiteSpace(stderr) ? stdout.Trim() : stderr.Trim());
    }

    /// <summary>
    /// Generates an unencrypted 4096-bit RSA GPG key in batch mode for unattended automation.
    /// </summary>
    public async Task<(bool Success, string Message)> GenerateAutomationGpgKeyAsync
    (
        string name = "Home-Lab Backup Manager",
        string email = "backup-manager@localhost",
        CancellationToken ct = default
    )
    {
        var batchSpec = $"""
            %no-protection
            Key-Type: RSA
            Key-Length: 4096
            Subkey-Type: RSA
            Subkey-Length: 4096
            Name-Real: {name}
            Name-Email: {email}
            Expire-Date: 0
            %commit
            """;

        var (exitCode, stdout, stderr) = await RunAsync(
            "gpg",
            ["--batch", "--gen-key"],
            stdinInput: batchSpec + "\n",
            ct: ct);

        return exitCode == 0
            ? (true, "Generated passphrase-less 4096-bit RSA GPG key.")
            : (false, string.IsNullOrWhiteSpace(stderr) ? stdout.Trim() : stderr.Trim());
    }

    /// <summary>
    /// Caches a GPG passphrase in <c>gpg-agent</c> for headless use without persisting it on disk.
    /// </summary>
    /// <remarks>Requires <c>allow-preset-passphrase</c> in <c>~/.gnupg/gpg-agent.conf</c> and a reloaded agent.</remarks>
    public async Task<(bool Success, string Message)> PresetGpgPassphraseAsync
    (
        string keygrip,
        string passphrase,
        CancellationToken ct = default
    )
    {
        // Debian/Ubuntu path; distros that relocate libexec helpers will need adjustment.
        const string presetBin = "/usr/lib/gnupg/gpg-preset-passphrase";
        if (!File.Exists(presetBin))
            return (false, $"'{presetBin}' not found on this system.");

        var (exitCode, stdout, stderr) = await RunAsync(
            presetBin,
            ["--preset", keygrip.Trim()],
            stdinInput: passphrase + "\n",
            ct: ct);

        if (exitCode == 0)
            return (true, "Passphrase cached in gpg-agent.");

        var err = string.IsNullOrWhiteSpace(stderr) ? stdout.Trim() : stderr.Trim();
        return (false, $"Failed to preset passphrase ({err}). Ensure 'allow-preset-passphrase' is in ~/.gnupg/gpg-agent.conf and reload gpg-agent.");
    }

    /// <summary>
    ///     Lists secret GPG keys and extracts each key's primary fingerprint, UID, and encryption keygrip.
    /// </summary>
    public async Task<List<GpgKeyInfo>> ListSecretGpgKeysAsync(CancellationToken ct = default)
    {
        var (exitCode, stdout, _) = await RunAsync(
            "gpg",
            ["--list-secret-keys", "--with-colons", "--with-keygrip"],
            ct: ct);

        var result = new List<GpgKeyInfo>();
        if (exitCode != 0)
            return result;

        string? currentFpr = null;
        string? currentUid = null;
        string? encKeygrip = null;
        var inEncSubkey = false;

        void Flush()
        {
            if (currentFpr is not null)
                result.Add(new GpgKeyInfo(currentFpr, currentUid ?? "(no uid)", encKeygrip));
            currentFpr = null;
            currentUid = null;
            encKeygrip = null;
            inEncSubkey = false;
        }

        // Colon-delimited GPG records group sec/ssb headers with subsequent fpr, uid, and grp lines.
        foreach (var line in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var cols = line.Split(':');
            if (cols.Length < 10) continue;

            switch (cols[0])
            {
                case "sec":
                    Flush();
                    inEncSubkey = cols.Length > 11 && cols[11].Contains('e', StringComparison.OrdinalIgnoreCase);
                    break;
                case "ssb":
                    inEncSubkey = cols.Length > 11 && cols[11].Contains('e', StringComparison.OrdinalIgnoreCase);
                    break;
                case "fpr" when currentFpr is null:
                    currentFpr = cols[9];
                    break;
                case "uid" when currentUid is null:
                    currentUid = cols[9];
                    break;
                case "grp" when inEncSubkey && encKeygrip is null:
                    encKeygrip = cols[9];
                    break;
            }
        }
        Flush();

        return result;
    }

    private static async Task<ToolCheck> CheckToolAsync(string tool, string[] versionArgs, CancellationToken ct)
    {
        try
        {
            var (exitCode, stdout, stderr) = await RunAsync(tool, versionArgs, ct: ct);
            if (exitCode != 0)
                return new ToolCheck(tool, false, null, stderr.Trim());

            // Filters ASCII banner dividers and pass's author line so UI badges show the version string.
            var firstLine = stdout
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault(l => !l.Trim('=').Equals(string.Empty) && !l.Contains("zx2c4"))
                ?? "installed";       
                     
            return new ToolCheck(tool, true, firstLine);
        }
        catch (Exception ex)
        {
            return new ToolCheck(tool, false, null, ex.Message);
        }
    }

    // Local helper (unlike ProcessRunner) adds stdin piping for secrets and batch GPG/pass commands.
    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunAsync
    (
        string fileName,
        IEnumerable<string> args,
        string? stdinInput = null,
        Dictionary<string, string>? envOverrides = null,
        CancellationToken ct = default
    )
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = stdinInput is not null,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        psi.Environment["PATH"] = BuildRuntimePath();
        if (envOverrides is not null)
        {
            foreach (var (k, v) in envOverrides)
                psi.Environment[k] = v;
        }

        foreach (var arg in args)
            psi.ArgumentList.Add(arg);

        using var process = new Process { StartInfo = psi };
        process.Start();

        try
        {
            if (stdinInput is not null)
            {
                await process.StandardInput.WriteAsync(stdinInput.AsMemory(), ct);
                await process.StandardInput.FlushAsync(ct);
                process.StandardInput.Close();
            }

            var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
            var stderrTask = process.StandardError.ReadToEndAsync(ct);

            await Task.WhenAll(stdoutTask, stderrTask, process.WaitForExitAsync(ct));
            return (process.ExitCode, await stdoutTask, await stderrTask);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch
            {
                // Process may have already exited.
            }
            throw;
        }    
    }
}