/// <summary>
/// One file to upload. <paramref name="Group"/> is the dropped folder's name, or null for a single file.
/// <paramref name="Machine"/> is the machine's name from the settings file, or null for the first machine.
/// </summary>
internal sealed record TransferItem(string File, string? RemoteDirectory, string? Group, string DisplayName, long Length, string? Machine = null)
{
    public string FullDisplayName => Group is null ? DisplayName : $"{Group}\\{DisplayName}";

    public string Key => $"{Machine}|{File}";
}

internal sealed record TransferFailure(string DisplayName, string Error);

/// <summary>How one machine did in a run. <paramref name="Error"/> is set if the machine could not be reached.</summary>
internal sealed record MachineResult(string? Name, int Total, int Uploaded, string? Error);

internal sealed record BatchResult(int Total, int Uploaded, IReadOnlyList<TransferFailure> Failures, string? FatalError, bool Cancelled)
{
    public const string ConnectPrefix = "Cannot connect to CNC: ";
    public const string SettingsPrefix = "Settings file problem: ";

    public IReadOnlyList<MachineResult> Machines { get; init; } = Array.Empty<MachineResult>();

    public bool Success => FatalError is null && !Cancelled && Failures.Count == 0 && Total > 0;
}

/// <summary>What the window shows; taken a couple of times per second.</summary>
internal sealed record EngineSnapshot(
    bool Running, bool Paused, bool Retrying, string? Group, string? File,
    int TotalCount, int DoneCount, long TotalBytes, long DoneBytes, long WireBytes,
    string? Machine = null, int MachineCount = 1)
{
    public int RemainingCount => Math.Max(0, TotalCount - DoneCount);
    public long RemainingBytes => Math.Max(0, TotalBytes - DoneBytes);

    public double Fraction => TotalBytes > 0
        ? Math.Clamp((double)DoneBytes / TotalBytes, 0, 1)
        : TotalCount > 0 ? (double)DoneCount / TotalCount : 0;
}

/// <summary>Async on/off switch: while paused, <see cref="WaitAsync"/> does not complete.</summary>
internal sealed class PauseGate
{
    private readonly object sync = new();
    private TaskCompletionSource? paused;

    public bool IsPaused { get { lock (sync) return paused is not null; } }

    public void Pause()
    {
        lock (sync) paused ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public void Resume()
    {
        TaskCompletionSource? waiting;
        lock (sync) { waiting = paused; paused = null; }
        waiting?.TrySetResult();
    }

    public Task WaitAsync(CancellationToken token)
    {
        lock (sync) return paused is null ? Task.CompletedTask : paused.Task.WaitAsync(token);
    }
}

/// <summary>
/// A queue of files uploaded one after another. Files for the same machine share one FTP session;
/// machines are uploaded one after the other. Files added while an upload is running join the same run.
/// Each failed file is retried once. If a machine cannot be reached, its files are skipped and the
/// other machines still get theirs.
/// </summary>
internal sealed class UploadEngine
{
    private readonly Func<string?, FtpSettings> settingsProvider;
    private readonly object sync = new();
    private readonly List<TransferItem> pending = new();
    private readonly HashSet<string> pendingKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(string? Machine, string Name, string Error)> failures = new();
    private readonly List<MachineCounter> machines = new();
    private CancellationTokenSource? cts;
    private TaskCompletionSource<BatchResult>? runCompletion;
    private TransferItem? current;
    private string? connectingTo;
    private bool running;
    private bool retrying;
    private int totalCount, doneCount, uploadedCount;
    private long totalBytes, finishedBytes;
    private long currentSent, wireBytes; // updated with Interlocked

    /// <param name="settingsProvider">
    /// Gives the connection settings for a machine name (null = the first machine). Called each time a
    /// machine's upload starts, so settings changes apply to the next upload.
    /// </param>
    public UploadEngine(Func<string?, FtpSettings> settingsProvider) => this.settingsProvider = settingsProvider;

    public UploadEngine(Func<FtpSettings> settingsProvider) : this(_ => settingsProvider()) { }

    public UploadEngine(FtpSettings settings) : this(_ => settings) { }

    public PauseGate Pause { get; } = new();

    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Raised when a run ends (all files done, or cancelled).</summary>
    public event Action<BatchResult>? Finished;

    public bool IsRunning { get { lock (sync) return running; } }

    /// <summary>Completes when the current run ends; null if nothing has run yet.</summary>
    public Task<BatchResult>? CurrentRun { get { lock (sync) return runCompletion?.Task; } }

    /// <summary>
    /// Adds files/folders to the queue for each of <paramref name="machineNames"/> (none = the first machine),
    /// starting a run if none is active. Returns the number of uploads added.
    /// </summary>
    public int Enqueue(IEnumerable<string> paths, IReadOnlyList<string?>? machineNames = null)
    {
        var files = TransferPlanner.Build(paths).ToList();
        if (files.Count == 0)
            return 0;

        var targets = machineNames is { Count: > 0 } ? machineNames : new string?[] { null };
        var added = 0;
        var start = false;
        CancellationToken token;
        lock (sync)
        {
            if (!running)
            {
                running = true;
                start = true;
                totalCount = doneCount = uploadedCount = 0;
                totalBytes = finishedBytes = 0;
                Interlocked.Exchange(ref currentSent, 0);
                Interlocked.Exchange(ref wireBytes, 0);
                failures.Clear();
                machines.Clear();
                cts = new CancellationTokenSource();
                runCompletion = new TaskCompletionSource<BatchResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                Pause.Resume();
            }

            foreach (var machine in targets)
            {
                var counter = Counter(machine);
                foreach (var file in files)
                {
                    var item = file with { Machine = machine };
                    if (!pendingKeys.Add(item.Key))
                        continue; // already waiting in the queue
                    pending.Add(item);
                    counter.Total++;
                    totalCount++;
                    totalBytes += item.Length;
                    added++;
                }
            }
            token = cts!.Token;
        }

        if (start)
            _ = RunAsync(token);
        return added;
    }

    /// <summary>Stops the current file and drops everything still queued.</summary>
    public void Cancel()
    {
        lock (sync) cts?.Cancel();
    }

    public EngineSnapshot GetSnapshot()
    {
        lock (sync)
        {
            var sent = Interlocked.Read(ref currentSent);
            return new EngineSnapshot(
                running, Pause.IsPaused, retrying, current?.Group, current?.DisplayName,
                totalCount, doneCount, totalBytes, finishedBytes + sent, Interlocked.Read(ref wireBytes),
                current?.Machine ?? connectingTo, Math.Max(1, machines.Count));
        }
    }

    private async Task RunAsync(CancellationToken token)
    {
        var cancelled = false;
        string? machine = null;
        BatchResult result;
        TaskCompletionSource<BatchResult>? completion;

        while (true)
        {
            lock (sync)
            {
                // Files may arrive while a session is closing: keep going until the queue is empty.
                if (cancelled || pending.Count == 0)
                {
                    pending.Clear();
                    pendingKeys.Clear();
                    current = null;
                    connectingTo = null;
                    retrying = false;
                    running = false;
                    result = BuildResult(cancelled);
                    completion = runCompletion;
                    break;
                }

                // Stay on the same machine while it has files waiting; then move on to the next machine in the queue.
                if (!pending.Any(item => SameMachine(item.Machine, machine)))
                    machine = pending[0].Machine;
                connectingTo = machine;
            }

            string? error = null;
            try
            {
                await using var session = new FtpSession(settingsProvider(machine));
                await ProcessQueueAsync(session, machine, token);
            }
            catch (SettingsException ex)
            {
                error = BatchResult.SettingsPrefix + ex.Message;
            }
            catch (Exception) when (token.IsCancellationRequested)
            {
                cancelled = true;
            }
            catch (FtpConnectionException ex)
            {
                error = BatchResult.ConnectPrefix + ex.Message;
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }

            if (error is not null)
                SkipMachine(machine, error);
        }

        completion?.TrySetResult(result);
        Finished?.Invoke(result);
    }

    private async Task ProcessQueueAsync(FtpSession session, string? machine, CancellationToken token)
    {
        while (true)
        {
            TransferItem item;
            lock (sync)
            {
                var index = pending.FindIndex(next => SameMachine(next.Machine, machine));
                if (index < 0)
                    return;
                item = pending[index];
                pending.RemoveAt(index);
                pendingKeys.Remove(item.Key);
                current = item;
                retrying = false;
                Interlocked.Exchange(ref currentSent, 0);
            }

            try
            {
                await Pause.WaitAsync(token);
                await UploadWithRetryAsync(session, item, token);
                lock (sync)
                {
                    uploadedCount++;
                    Counter(item.Machine).Uploaded++;
                }
            }
            catch (Exception ex) when (!token.IsCancellationRequested && ex is not FtpConnectionException)
            {
                lock (sync) failures.Add((item.Machine, item.FullDisplayName, ex.Message));
            }
            finally
            {
                lock (sync)
                {
                    doneCount++;
                    finishedBytes += item.Length;
                    Interlocked.Exchange(ref currentSent, 0);
                    current = null;
                }
            }
        }
    }

    /// <summary>The machine cannot be reached: drop its waiting files and remember why.</summary>
    private void SkipMachine(string? machine, string error)
    {
        lock (sync)
        {
            foreach (var item in pending.Where(item => SameMachine(item.Machine, machine)).ToList())
            {
                pending.Remove(item);
                pendingKeys.Remove(item.Key);
                doneCount++;
                finishedBytes += item.Length;
            }
            Counter(machine).Error ??= error;
        }
    }

    private async Task UploadWithRetryAsync(FtpSession session, TransferItem item, CancellationToken token)
    {
        try
        {
            await session.UploadAsync(item.File, item.RemoteDirectory, OnBytesSent, Pause, token);
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            lock (sync) retrying = true;
            Interlocked.Exchange(ref currentSent, 0);
            await Task.Delay(RetryDelay, token);
            await Pause.WaitAsync(token);
            await session.UploadAsync(item.File, item.RemoteDirectory, OnBytesSent, Pause, token);
        }
    }

    private void OnBytesSent(long count)
    {
        Interlocked.Add(ref currentSent, count);
        Interlocked.Add(ref wireBytes, count);
    }

    /// <summary>Call with <see cref="sync"/> held.</summary>
    private BatchResult BuildResult(bool cancelled)
    {
        var several = machines.Count > 1;
        string Label(string? machine) => machine ?? AppSettings.SingleMachineName;

        var list = new List<TransferFailure>();
        string? fatal = null;
        if (!several && machines.Count == 1 && machines[0].Error is string onlyError)
        {
            // One machine and it could not be reached: the whole upload stopped.
            fatal = onlyError;
        }
        else
        {
            foreach (var counter in machines.Where(c => c.Error is not null))
                list.Add(new TransferFailure(Label(counter.Name), counter.Error!));
        }

        list.AddRange(failures.Select(f => new TransferFailure(several ? $"{Label(f.Machine)}: {f.Name}" : f.Name, f.Error)));

        return new BatchResult(totalCount, uploadedCount, list, fatal, cancelled)
        {
            Machines = machines.Select(c => new MachineResult(c.Name, c.Total, c.Uploaded, c.Error)).ToArray(),
        };
    }

    /// <summary>Call with <see cref="sync"/> held.</summary>
    private MachineCounter Counter(string? machine)
    {
        var counter = machines.FirstOrDefault(c => SameMachine(c.Name, machine));
        if (counter is null)
        {
            counter = new MachineCounter(machine);
            machines.Add(counter);
        }
        return counter;
    }

    private static bool SameMachine(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private sealed class MachineCounter(string? name)
    {
        public string? Name { get; } = name;
        public int Total { get; set; }
        public int Uploaded { get; set; }
        public string? Error { get; set; }
    }
}

internal static class TransferPlanner
{
    /// <summary>Expands files and folders (recursively) into upload items, keeping folder structure.</summary>
    public static IEnumerable<TransferItem> Build(IEnumerable<string> paths)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            if (File.Exists(path))
            {
                var file = Path.GetFullPath(path);
                if (seen.Add(file))
                    yield return new TransferItem(file, null, null, Path.GetFileName(file), new FileInfo(file).Length);
                continue;
            }

            if (!Directory.Exists(path))
                continue;

            var root = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var rootName = Path.GetFileName(root);
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).OrderBy(value => value, StringComparer.OrdinalIgnoreCase))
            {
                var fullPath = Path.GetFullPath(file);
                if (!seen.Add(fullPath))
                    continue;

                var relativeDirectory = Path.GetDirectoryName(Path.GetRelativePath(root, fullPath));
                var remoteDirectory = string.IsNullOrEmpty(relativeDirectory) || relativeDirectory == "."
                    ? rootName
                    : $"{rootName}/{relativeDirectory.Replace(Path.DirectorySeparatorChar, '/').Replace(Path.AltDirectorySeparatorChar, '/')}";
                var displayName = Path.GetRelativePath(root, fullPath);
                yield return new TransferItem(fullPath, remoteDirectory, rootName, displayName, new FileInfo(fullPath).Length);
            }
        }
    }
}
