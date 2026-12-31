using System.Text.Json;

namespace Falah.PrintAgent;

/// <summary>
/// Attempts that physically happened but that the server has not acknowledged.
///
/// Reporting is the one step that can fail AFTER the printer has already printed. When it failed,
/// the job stayed Pending on the server, the next poll handed the agent the same job, and the agent
/// printed it again - three failed reports, three tickets out of the kitchen printer, for one order.
/// The kitchen cooks what it is handed.
///
/// So an attempt whose outcome could not be delivered is written down here first, on disk, before
/// the agent moves on. Whatever happens next - another poll, a crash, the station losing power - the
/// agent finds the record, re-reports the SAME attempt, and prints nothing. The record is removed
/// only once the server has actually taken it.
///
/// Written to a file rather than kept in memory for the same reason RetainedRequest is: a station
/// that loses power between printing and reporting is exactly the case this exists for.
/// </summary>
public sealed class UnreportedAttemptStore
{
    private readonly string _path;
    private readonly object _gate = new();
    private Dictionary<string, StoredAttempt> _attempts;

    public sealed record StoredAttempt(string AttemptRequestId, bool Succeeded, string? Error, DateTimeOffset AtUtc, string? ClaimId = null);

    private readonly List<string> _setAside = new();

    public UnreportedAttemptStore(string path)
    {
        _path = path;
        _attempts = Load(path, _setAside);
    }

    public static UnreportedAttemptStore ForRoute(string directory, string route, string? legacyDirectory = null)
    {
        var probe = Path.Combine(directory, $".falah-journal-probe-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(probe + ".tmp", "journal write probe");
            File.Move(probe + ".tmp", probe, overwrite: true);
            File.Delete(probe);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"Print-attempt journal folder '{directory}' is not writable by '{Environment.UserName}'.", ex);
        }
        finally
        {
            try { File.Delete(probe + ".tmp"); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            try { File.Delete(probe); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        var canonical = Enum.Parse<Falah.Domain.Printing.PrintRoute>(route, true).ToString();
        var store = new UnreportedAttemptStore(Path.Combine(directory, $"unreported-print-attempts-{canonical}.json"));
        // Preserve any outcomes recorded by the earlier shared journal. Each route only ever
        // looks up its own pending job ids; do not delete the legacy file during an upgrade.
        foreach (var entry in Load(Path.Combine(directory, "unreported-print-attempts.json"), store._setAside))
            if (store.Find(entry.Key) is null) store.Remember(entry.Key, entry.Value);
        if (!string.IsNullOrWhiteSpace(legacyDirectory)
            && !string.Equals(Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar),
                Path.GetFullPath(legacyDirectory).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
        {
            foreach (var file in new[] { $"unreported-print-attempts-{canonical}.json", "unreported-print-attempts.json" })
                foreach (var entry in Load(Path.Combine(legacyDirectory, file), store._setAside))
                    if (store.Find(entry.Key) is null) store.Remember(entry.Key, entry.Value);
        }
        return store;
    }

    private static Dictionary<string, StoredAttempt> Load(string path, List<string> setAside)
    {
        try
        {
            if (!File.Exists(path)) return new();
            var bytes = File.ReadAllBytes(path);
            if (IsTornWrite(bytes))
            {
                // A power cut while the file was being replaced (2026-12-30, Charcoal: 329 zero bytes). It records nothing,
                // and nothing it could have recorded can print twice: a job is Sending on the server before any byte leaves,
                // and the server never hands a Sending job out again. Keep the file for inspection and carry on.
                var keptAs = $"{path}.bad-{DateTime.UtcNow:yyyyMMdd-HHmmss}";
                if (File.Exists(keptAs)) keptAs += $"-{Guid.NewGuid():N}";
                File.Move(path, keptAs);
                setAside.Add(keptAs);
                return new();
            }
            return JsonSerializer.Deserialize<Dictionary<string, StoredAttempt>>(bytes) ?? new();
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("Cannot read the print-attempt journal. Restore or inspect it before printing; ignoring it could duplicate tickets.", ex);
        }
    }

    /// <summary>Empty, or nothing but zero bytes: what Windows leaves when power goes while a file is replaced. Anything
    /// else that does not parse is content somebody or something wrote, and still stops the agent.</summary>
    private static bool IsTornWrite(byte[] bytes) => Array.TrueForAll(bytes, b => b == 0);

    private void Save()
    {
        var directory = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        // Written to a temp file and moved into place, so a station losing power mid-write finds
        // either the old file or the new one, never half of either. The bytes are on the disk before the
        // move: without that, Windows can commit the rename and lose the data, leaving a file of zeros.
        var temporary = _path + ".tmp";
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        {
            stream.Write(JsonSerializer.SerializeToUtf8Bytes(_attempts));
            stream.Flush(flushToDisk: true);
        }
        File.Move(temporary, _path, overwrite: true);
    }

    public StoredAttempt? Find(string printJobId)
    {
        lock (_gate) return _attempts.GetValueOrDefault(printJobId);
    }

    public void Remember(string printJobId, StoredAttempt attempt)
    {
        lock (_gate)
        {
            _attempts[printJobId] = attempt;
            Save();
        }
    }

    public void Forget(string printJobId)
    {
        lock (_gate)
        {
            if (_attempts.Remove(printJobId)) Save();
        }
    }

    public IReadOnlyDictionary<string, StoredAttempt> Snapshot()
    {
        lock (_gate) return new Dictionary<string, StoredAttempt>(_attempts);
    }

    /// <summary>Journal files found torn by a power cut and renamed aside while loading (for the agent's log).</summary>
    public IReadOnlyList<string> SetAside => _setAside;

    public int Count
    {
        get { lock (_gate) return _attempts.Count; }
    }
}
