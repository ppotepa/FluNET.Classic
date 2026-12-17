namespace FluNET.Classic.Core;

/// <summary>
/// Process-wide keyed async lock that serializes writes to the same file path.
/// Writes to different paths stay concurrent; idle keys are released so the table does not grow.
/// </summary>
public static class FileWriteLock
{
    // Windows and default macOS volumes are case-insensitive; over-serializing on a case-sensitive
    // macOS volume is harmless, under-serializing on a case-insensitive one is not.
    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static readonly Dictionary<string, Gate> Gates = new(PathComparer);

    /// <summary>Waits until no other writer in this process holds <paramref name="path"/>; dispose the result to release it.</summary>
    public static async ValueTask<IDisposable> AcquireAsync(string path, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        string key = Path.GetFullPath(path);
        Gate gate;
        lock (Gates)
        {
            if (!Gates.TryGetValue(key, out gate!))
                Gates[key] = gate = new Gate();
            gate.References++;
        }
        try
        {
            await gate.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            Unreference(key, gate);
            throw;
        }
        return new Lease(key, gate);
    }

    /// <summary>
    /// Holds several paths at once, as a move or copy does for its source and destination. Paths are taken in one
    /// fixed order, so two operations that need the same pair cannot wait for each other.
    /// </summary>
    public static async ValueTask<IDisposable> AcquireAllAsync(IEnumerable<string> paths, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(paths);
        string[] keys = paths.Select(Path.GetFullPath).Distinct(PathComparer).Order(PathComparer).ToArray();
        var leases = new List<IDisposable>(keys.Length);
        try
        {
            foreach (string key in keys)
                leases.Add(await AcquireAsync(key, cancellationToken).ConfigureAwait(false));
        }
        catch
        {
            ReleaseAll(leases);
            throw;
        }
        return new Leases(leases);
    }

    private static void ReleaseAll(List<IDisposable> leases)
    {
        for (int i = leases.Count - 1; i >= 0; i--)
            leases[i].Dispose();
    }

    private sealed class Leases(List<IDisposable> leases) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                ReleaseAll(leases);
        }
    }

    private static void Unreference(string key, Gate gate)
    {
        lock (Gates)
        {
            if (--gate.References == 0)
                Gates.Remove(key);
        }
    }

    private sealed class Gate
    {
        public readonly SemaphoreSlim Semaphore = new(1, 1);
        public int References;
    }

    private sealed class Lease(string key, Gate gate) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            gate.Semaphore.Release();
            Unreference(key, gate);
        }
    }
}
