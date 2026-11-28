using System.IO;
using System.Security.Cryptography;

namespace RedRoute.Setup;

/// <summary>
/// Writes the embedded MSI next to the unelevated setup UI and returns a read-only handle that denies writing,
/// renaming and deleting the package. Windows Installer elevates on its own and reads the package through that
/// path while the handle is held, so the verified bytes are the ones that get installed.
/// </summary>
internal sealed class InstallerPayload : IDisposable
{
    public string Folder { get; }
    public string Path { get; }
    private FileStream? lockHandle;

    private InstallerPayload(string folder, string path) { Folder = folder; Path = path; }

    public static InstallerPayload Write(Stream source, string parent, Func<long, bool>? progress = null)
    {
        // A fresh random folder: never reuse a directory or file that something else created first.
        var folder = System.IO.Path.Combine(parent, "RED_ROUTE-" + Guid.NewGuid().ToString("N"));
        if (Directory.Exists(folder)) throw new IOException("Временная папка установки уже существует.");
        Directory.CreateDirectory(folder);
        var payload = new InstallerPayload(folder, System.IO.Path.Combine(folder, "RED_ROUTE.msi"));
        try
        {
            byte[] expected;
            using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            using (var destination = new FileStream(payload.Path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var buffer = new byte[1024 * 1024]; int count; long written = 0;
                while ((count = source.Read(buffer)) > 0)
                {
                    hash.AppendData(buffer, 0, count); destination.Write(buffer, 0, count); written += count;
                    if (progress?.Invoke(written) == false) throw new OperationCanceledException();
                }
                destination.Flush(true);
                expected = hash.GetHashAndReset();
            }
            // Between closing the writer and opening this handle another process of the same user could swap the
            // file. Hash the bytes behind the read handle: once it is open, the file can no longer change.
            payload.lockHandle = new FileStream(payload.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var actual = SHA256.HashData(payload.lockHandle);
            if (!CryptographicOperations.FixedTimeEquals(expected, actual)) throw new IOException("Пакет установки был изменён до запуска Windows Installer.");
            return payload;
        }
        catch { payload.Dispose(); throw; }
    }

    public void Dispose()
    {
        lockHandle?.Dispose(); lockHandle = null;
        // Delete only the exact temporary payload created above; never recursively remove a directory.
        try
        {
            if (File.Exists(Path)) File.Delete(Path);
            if (Directory.Exists(Folder)) Directory.Delete(Folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* Temp cleanup must not turn a successful installation into an error. */ }
    }
}
