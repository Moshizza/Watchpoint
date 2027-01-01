using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Watchpoint.Secrets.Contracts;
using Watchpoint.Storage.Contracts;

namespace Watchpoint.Secrets.Internal;

/// <summary>Where the master key lives (spec SEC §6.2).</summary>
internal interface IMasterKeyProvider
{
    string Name { get; }

    bool IsAvailable();

    /// <summary>Loads the key, creating it on first start where allowed; logs 2201/2202.</summary>
    /// <exception cref="SecretsException"><c>secrets.master_key.unavailable</c>.</exception>
    MasterKey LoadOrCreate();

    /// <summary>Keeps the key of a cluster; one that exists already is never replaced.</summary>
    /// <exception cref="SecretsException"><c>secrets.master_key.unavailable</c>.</exception>
    void Import(MasterKey key);
}

/// <summary><c>file</c>: raw 32 bytes in <c>&lt;Data&gt;/secrets/master.key</c>, mode 0400 (default on Linux).</summary>
internal sealed class FileMasterKeyProvider(SecretsOptions options, ILogger logger) : IMasterKeyProvider
{
    public const string ProviderName = "file";
    private const UnixFileMode Allowed = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    public string Name => ProviderName;

    /// <summary>Tests: runs once the file is there and before the key is in it.</summary>
    internal Action? WhileWriting { get; set; }

    public string KeyPath => Path.Join(options.SecretsDirectory, "master.key");

    public bool IsAvailable() => true;

    public MasterKey LoadOrCreate()
    {
        if (!File.Exists(KeyPath))
        {
            var created = MasterKey.Generate();
            if (SecureFiles.CreateOnce(KeyPath, created.Bytes, WhileWriting))
            {
                SecretsLog.MasterKeyCreated(logger, created.KeyId, Name);
                return created;
            }

            created.Dispose(); // another process was first: its key counts
        }

        FinalName.RemoveLeft(KeyPath);
        if (!OperatingSystem.IsWindows() && (File.GetUnixFileMode(KeyPath) & ~Allowed) != 0)
        {
            SecretsLog.MasterKeyPermissionsTooWide(logger, KeyPath);
        }

        var bytes = SecureFiles.ReadAll(KeyPath);
        try
        {
            if (bytes.Length != MasterKey.Size)
            {
                throw new SecretsException(SecretsErrors.MasterKeyUnavailable(Name, $"{KeyPath} holds {bytes.Length} bytes, not {MasterKey.Size}; {SecureFiles.WhenToDelete}"));
            }

            var key = new MasterKey(bytes);
            SecretsLog.MasterKeyLoaded(logger, key.KeyId, Name);
            return key;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    public void Import(MasterKey key)
    {
        if (!SecureFiles.CreateOnce(KeyPath, key.Bytes, WhileWriting))
        {
            throw SecureFiles.Exists(KeyPath, Name);
        }
    }
}

/// <summary><c>environment</c>: <c>WATCHPOINT_MASTER_KEY</c> (base64) or <c>WATCHPOINT_MASTER_KEY_FILE</c>; never created.</summary>
internal sealed class EnvironmentMasterKeyProvider(Func<string, string?> environment, ILogger logger) : IMasterKeyProvider
{
    public const string ProviderName = "environment";
    public const string KeyVariable = "WATCHPOINT_MASTER_KEY";
    public const string FileVariable = "WATCHPOINT_MASTER_KEY_FILE";

    public string Name => ProviderName;

    public bool IsAvailable() => environment(KeyVariable) is not null || environment(FileVariable) is not null;

    public MasterKey LoadOrCreate()
    {
        byte[] bytes;
        if (environment(KeyVariable) is { } base64)
        {
            try
            {
                bytes = Convert.FromBase64String(base64.Trim());
            }
            catch (FormatException)
            {
                throw new SecretsException(SecretsErrors.MasterKeyUnavailable(Name, $"{KeyVariable} is not base64"));
            }
        }
        else if (environment(FileVariable) is { } file && File.Exists(file))
        {
            bytes = File.ReadAllBytes(file);
        }
        else
        {
            throw new SecretsException(SecretsErrors.MasterKeyUnavailable(Name, $"{KeyVariable} or {FileVariable} is not set"));
        }

        try
        {
            if (bytes.Length != MasterKey.Size)
            {
                throw new SecretsException(SecretsErrors.MasterKeyUnavailable(Name, $"the key has {bytes.Length} bytes, {MasterKey.Size} expected"));
            }

            var key = new MasterKey(bytes);
            SecretsLog.MasterKeyLoaded(logger, key.KeyId, Name);
            return key;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    /// <summary>The operator sets the variable: nothing is written, and the caller checks that it is the same key.</summary>
    public void Import(MasterKey key)
    {
    }
}

/// <summary><c>dpapi</c>: the key protected by DPAPI (LocalMachine) in <c>&lt;Data&gt;/secrets/master.key.dpapi</c> (default on Windows).</summary>
internal sealed class DpapiMasterKeyProvider(SecretsOptions options, ILogger logger) : IMasterKeyProvider
{
    public const string ProviderName = "dpapi";

    public string Name => ProviderName;

    /// <summary>Tests: runs once the file is there and before the key is in it.</summary>
    internal Action? WhileWriting { get; set; }

    public string KeyPath => Path.Join(options.SecretsDirectory, "master.key.dpapi");

    public bool IsAvailable() => OperatingSystem.IsWindows();

    public MasterKey LoadOrCreate() =>
        OperatingSystem.IsWindows()
            ? LoadOrCreateWindows()
            : throw new SecretsException(SecretsErrors.MasterKeyUnavailable(Name, "DPAPI exists on Windows only"));

    public void Import(MasterKey key)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new SecretsException(SecretsErrors.MasterKeyUnavailable(Name, "DPAPI exists on Windows only"));
        }

        if (!Protect(key))
        {
            throw SecureFiles.Exists(KeyPath, Name);
        }
    }

    [SupportedOSPlatform("windows")]
    private bool Protect(MasterKey key)
    {
        var plain = key.Bytes.ToArray();
        try
        {
            return SecureFiles.CreateOnce(KeyPath, ProtectedData.Protect(plain, Encoding.UTF8.GetBytes("watchpoint-master|" + options.NodeId), DataProtectionScope.LocalMachine), WhileWriting);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    [SupportedOSPlatform("windows")]
    private MasterKey LoadOrCreateWindows()
    {
        if (!File.Exists(KeyPath))
        {
            var created = MasterKey.Generate();
            if (Protect(created))
            {
                SecretsLog.MasterKeyCreated(logger, created.KeyId, Name);
                return created;
            }

            created.Dispose(); // another process was first: its key counts
        }

        FinalName.RemoveLeft(KeyPath);
        byte[] bytes;
        try
        {
            bytes = ProtectedData.Unprotect(SecureFiles.ReadAll(KeyPath), Encoding.UTF8.GetBytes("watchpoint-master|" + options.NodeId), DataProtectionScope.LocalMachine);
        }
        catch (CryptographicException ex)
        {
            throw new SecretsException(SecretsErrors.MasterKeyUnavailable(Name, $"DPAPI could not unprotect {KeyPath}; {SecureFiles.WhenToDelete}"), ex);
        }

        try
        {
            var key = new MasterKey(bytes);
            SecretsLog.MasterKeyLoaded(logger, key.KeyId, Name);
            return key;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }
}

/// <summary>Files readable by the service account only.</summary>
internal static class SecureFiles
{
    /// <summary>What an operator may do about a key file that cannot be used.</summary>
    public const string WhenToDelete = "delete it only on a node that never ran, the secrets of any other node are lost with it";

    public static void EnsureDirectory(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(path); // ACL set by the installer (DEP)
        }
        else
        {
            Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    public static SecretsException Exists(string path, string provider) =>
        new(SecretsErrors.MasterKeyUnavailable(provider, $"{path} exists: this node has secrets of its own"));

    /// <summary>
    /// Creates a read-only file that is there completely or not at all, whenever the process or the power ends
    /// (spec SEC §6.2): written and flushed under another name, then given its own in one step.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <param name="content">What it holds.</param>
    /// <param name="whileWriting">Tests: see <see cref="WriteNew"/>.</param>
    /// <returns><see langword="false"/> when the file is there already, also when another process was faster: it is never replaced.</returns>
    public static bool CreateOnce(string path, ReadOnlySpan<byte> content, Action? whileWriting = null)
    {
        if (File.Exists(path))
        {
            return false;
        }

        var folder = Path.GetDirectoryName(path)!;
        var newFolder = !Directory.Exists(folder);
        var temp = FinalName.TemporaryFor(path);
        var created = true;
        try
        {
            WriteNew(temp, content, readOnly: true, whileWriting);
            created = FinalName.TryGiveName(temp, path);
        }
        catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && File.Exists(path))
        {
            created = false; // another process was faster, and may have removed the file of this one
        }

        if (created)
        {
            FinalName.FlushFolder(folder);
            if (newFolder)
            {
                FinalName.FlushFolder(Path.GetDirectoryName(folder)!);
            }
        }

        FinalName.RemoveLeft(path);
        return created;
    }

    /// <summary>Reads a file that got its name in one step, also while another process is still at that step.</summary>
    /// <param name="path">The file.</param>
    /// <returns>What it holds; no other copy of it is left in memory.</returns>
    public static byte[] ReadAll(string path)
    {
        using var stream = FinalName.OpenRead(path, bufferSize: 0);
        var content = new byte[stream.Length];
        stream.ReadExactly(content);
        return content;
    }

    /// <summary>Creates a file only the service account can read, and flushes it.</summary>
    /// <param name="path">The file; it must not exist.</param>
    /// <param name="content">What it holds.</param>
    /// <param name="readOnly">Whether its owner can only read it.</param>
    /// <param name="created">Tests: runs once the file is there and before its content.</param>
    public static void WriteNew(string path, ReadOnlySpan<byte> content, bool readOnly, Action? created = null)
    {
        EnsureDirectory(Path.GetDirectoryName(path)!);
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = readOnly ? UnixFileMode.UserRead : UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using var stream = new FileStream(path, options);
        created?.Invoke();
        stream.Write(content);
        stream.Flush(flushToDisk: true);
    }
}
