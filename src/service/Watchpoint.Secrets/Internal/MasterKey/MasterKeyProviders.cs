using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Watchpoint.Secrets.Contracts;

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

        SecureFiles.RemoveLeft(KeyPath);
        if (!OperatingSystem.IsWindows() && (File.GetUnixFileMode(KeyPath) & ~Allowed) != 0)
        {
            SecretsLog.MasterKeyPermissionsTooWide(logger, KeyPath);
        }

        var bytes = File.ReadAllBytes(KeyPath);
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

        SecureFiles.RemoveLeft(KeyPath);
        byte[] bytes;
        try
        {
            bytes = ProtectedData.Unprotect(File.ReadAllBytes(KeyPath), Encoding.UTF8.GetBytes("watchpoint-master|" + options.NodeId), DataProtectionScope.LocalMachine);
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
internal static partial class SecureFiles
{
    /// <summary>What an operator may do about a key file that cannot be used.</summary>
    public const string WhenToDelete = "delete it only on a node that never ran, the secrets of any other node are lost with it";

    private const string LeftSuffix = ".tmp";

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
        var temp = path + "." + Guid.NewGuid().ToString("N") + LeftSuffix;
        var created = true;
        try
        {
            WriteNew(temp, content, readOnly: true, whileWriting);
            created = TryGiveName(temp, path);
        }
        catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && File.Exists(path))
        {
            created = false; // another process was faster, and may have removed the file of this one
        }

        if (created)
        {
            FlushFolder(folder);
            if (newFolder)
            {
                FlushFolder(Path.GetDirectoryName(folder)!);
            }
        }

        RemoveLeft(path);
        return created;
    }

    /// <summary>
    /// Removes what an earlier <see cref="CreateOnce"/> left when it was cut. Only once the file itself is there: a process
    /// that still writes has lost then. Even so its file is left alone while it is open.
    /// </summary>
    public static void RemoveLeft(string path)
    {
        foreach (var left in Directory.GetFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + "." + new string('?', 32) + LeftSuffix))
        {
            try
            {
                // Shared with readers: the file can be a second name of the key itself, which another process reads.
                new FileStream(left, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1, FileOptions.DeleteOnClose).Dispose();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Still written, or removed meanwhile; the next start tries again.
            }
        }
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

    /// <summary>
    /// The last step. On Linux File.Move looks first and renames then, so that two processes at once could replace a key;
    /// a hard link fails when the name is taken. Windows: File.Move does too.
    /// </summary>
    private static bool TryGiveName(string temp, string path)
    {
        const int Taken = 17; // EEXIST
        if (!OperatingSystem.IsWindows())
        {
            if (Link(temp, path) == 0)
            {
                File.Delete(temp);
                return true;
            }

            if (Marshal.GetLastPInvokeError() == Taken)
            {
                return false;
            }
        }

        File.Move(temp, path, overwrite: false); // also a file system without hard links
        return true;
    }

    /// <summary>A new name survives a power cut only once its folder is flushed too; Windows (NTFS) journals it.</summary>
    private static void FlushFolder(string folder)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        const int NotSupported = 22; // EINVAL: some network shares cannot flush a folder.
        var descriptor = Open(folder, 0);
        if (descriptor < 0)
        {
            throw new IOException($"Cannot open {folder} (errno {Marshal.GetLastPInvokeError()}).");
        }

        try
        {
            if (FSync(descriptor) != 0 && Marshal.GetLastPInvokeError() is not NotSupported and var error)
            {
                throw new IOException($"Cannot flush {folder} (errno {error}).");
            }
        }
        finally
        {
            _ = Close(descriptor);
        }
    }

    [LibraryImport("libc", EntryPoint = "link", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Link(string existing, string added);

    [LibraryImport("libc", EntryPoint = "open", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Open(string path, int flags);

    [LibraryImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static partial int FSync(int descriptor);

    [LibraryImport("libc", EntryPoint = "close", SetLastError = true)]
    private static partial int Close(int descriptor);
}
