namespace AgentKernel.Next.Infrastructure.FileSystem;

public sealed partial class FileSystemAgentStore
{
    // Lock order: _gate, original authority locks, then this same-root cross-process
    // guard. Once acquired, use direct reads/writes only: never await another lock.
    // The shared publication guard covers new identities as well as existing rows,
    // unlike a list of per-record locks. Release it before any dispatch callback;
    // the original dispatch fence still spans registration and synchronous start.
    private string ClosureGuardPath => Path.Combine(_rootDirectory, ".authority-closure.lock");

    // Internal barrier seam: no authority payloads or storage paths are exposed.
    internal Action? ClosureGuardAcquiring { get; set; }

    private Task<FileStream> AcquireClosureGuardAsync(CancellationToken cancellationToken)
    {
        ClosureGuardAcquiring?.Invoke();
        return AcquireExclusiveFileLockAsync(ClosureGuardPath, cancellationToken);
    }
}
