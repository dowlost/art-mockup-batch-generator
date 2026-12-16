using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Google.Apis.Drive.v3;
using Google.Apis.Upload;
using DriveFile = Google.Apis.Drive.v3.Data.File;

namespace ArtMockups;

public sealed record SyncRequest(string FolderId, string ExpectName, string[] Numbers);

/// <summary>
/// Pushes local artworks + their generated scenes into one Drive folder (the "MJ - Quadros" holding folder).
/// Same name + same content: skipped. Same name, different content: overwritten in place (id and link kept).
/// New name: added. Old scene files of an artwork that the new set supersedes (e.g. the old .jpg scenes and
/// *_loop.mp4) are moved to the Drive trash (recoverable for 30 days) once that artwork uploaded without errors.
/// </summary>
public sealed class DriveSync(GoogleDriveAuth auth, AppPaths paths)
{
    sealed class Job
    {
        public string State = "idle"; // running | done | failed
        public string? Folder;
        public int TotalFiles, DoneFiles, Uploaded, Overwritten, Skipped, Trashed;
        public long TotalBytes, DoneBytes;
        public string? Current;
        public readonly ConcurrentQueue<string> Errors = new();
        public readonly ConcurrentQueue<string> Log = new();
        public DateTime Started = DateTime.UtcNow;
    }

    Job _job = new();
    readonly object _lock = new();
    string LogFile => Path.Combine(paths.DataDir, "drive-sync-log.txt");

    public object Snapshot()
    {
        var j = _job;
        return new
        {
            j.State, j.Folder, j.TotalFiles, j.DoneFiles, j.Uploaded, j.Overwritten, j.Skipped, j.Trashed,
            mbTotal = j.TotalBytes / 1048576, mbDone = j.DoneBytes / 1048576, j.Current,
            errors = j.Errors.ToArray(), seconds = (int)(DateTime.UtcNow - j.Started).TotalSeconds,
        };
    }

    public object Start(SyncRequest r)
    {
        if (r.Numbers.Length == 0 || r.Numbers.Any(n => !Regex.IsMatch(n, @"^\d{4}$")))
            throw new ArgumentException("Numbers must be a list of four-digit artwork numbers, e.g. [\"0014\", \"0018\"].");
        lock (_lock)
        {
            if (_job.State == "running") throw new InvalidOperationException("A sync is already running.");
            _job = new Job { State = "running", Folder = r.FolderId };
        }
        var job = _job;
        _ = Task.Run(async () =>
        {
            try { await RunAsync(r, job); job.State = job.Errors.IsEmpty ? "done" : "done-with-errors"; }
            catch (Exception e) { job.Errors.Enqueue(e.Message); job.State = "failed"; }
            finally { job.Current = null; File.WriteAllLines(LogFile, job.Log); }
        });
        return Snapshot();
    }

    static string Mime(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".png" => "image/png", ".jpg" or ".jpeg" => "image/jpeg", ".mp4" => "video/mp4", ".webp" => "image/webp", _ => "application/octet-stream",
    };

    static string Md5(string path)
    {
        using var s = File.OpenRead(path);
        return Convert.ToHexString(MD5.HashData(s)).ToLowerInvariant();
    }

    /// <summary>The local files for one artwork: the original (not the upscaled *_print) and every generated scene file.</summary>
    List<string> LocalFiles(string num)
    {
        var files = new List<string>();
        var art = Directory.EnumerateFiles(Path.Combine(paths.DataDir, "artworks"))
            .FirstOrDefault(f => Regex.IsMatch(Path.GetFileName(f), $@"^{num}\.(png|jpe?g|webp)$", RegexOptions.IgnoreCase));
        if (art != null) files.Add(art);
        files.AddRange(Directory.EnumerateFiles(paths.OutputDir)
            .Where(f => Regex.IsMatch(Path.GetFileName(f), $@"^{num}(-split)?__.+\.(png|jpe?g|mp4)$", RegexOptions.IgnoreCase)));
        return files;
    }

    async Task RunAsync(SyncRequest r, Job job)
    {
        using var drive = await auth.ConnectAsync();
        var folderReq = drive.Files.Get(r.FolderId);
        folderReq.Fields = "id,name,mimeType";
        var folder = await folderReq.ExecuteAsync();
        if (folder.MimeType != "application/vnd.google-apps.folder" || folder.Name != r.ExpectName)
            throw new InvalidOperationException($"Refusing to write: folder {r.FolderId} is not named '{r.ExpectName}'.");

        // what is in the folder now
        var remote = new Dictionary<string, DriveFile>(StringComparer.Ordinal);
        string? page = null;
        do
        {
            var lr = drive.Files.List();
            lr.Q = $"'{r.FolderId}' in parents and trashed = false";
            lr.Fields = "nextPageToken, files(id,name,md5Checksum,size)";
            lr.PageSize = 1000; lr.PageToken = page;
            var res = await lr.ExecuteAsync();
            foreach (var f in res.Files) remote[f.Name] = f;
            page = res.NextPageToken;
        } while (page != null);

        var plan = r.Numbers.Select(n => (num: n, files: LocalFiles(n))).ToList();
        job.TotalFiles = plan.Sum(p => p.files.Count);
        job.TotalBytes = plan.Sum(p => p.files.Sum(f => new FileInfo(f).Length));
        job.Log.Enqueue($"{DateTime.Now:s} start: {plan.Count} artworks, {job.TotalFiles} files, {job.TotalBytes / 1048576} MB into '{folder.Name}'");

        foreach (var (num, files) in plan)
        {
            var failed = false;
            if (files.Count == 0) { job.Errors.Enqueue($"{num}: no local files found"); continue; }
            await Parallel.ForEachAsync(files, new ParallelOptions { MaxDegreeOfParallelism = 3 }, async (path, ct) =>
            {
                var name = Path.GetFileName(path);
                var size = new FileInfo(path).Length;
                try
                {
                    job.Current = name;
                    if (remote.TryGetValue(name, out var ex))
                    {
                        if (string.Equals(ex.Md5Checksum, Md5(path), StringComparison.OrdinalIgnoreCase)) { Interlocked.Increment(ref job.Skipped); job.Log.Enqueue($"skip      {name}"); }
                        else
                        {
                            await using var s = File.OpenRead(path);
                            var up = drive.Files.Update(new DriveFile(), ex.Id, s, Mime(name));
                            up.ChunkSize = 8 * 1024 * 1024;
                            var pr = await up.UploadAsync(ct);
                            if (pr.Status != UploadStatus.Completed) throw pr.Exception ?? new Exception("upload did not complete");
                            Interlocked.Increment(ref job.Overwritten); job.Log.Enqueue($"overwrite {name}");
                        }
                    }
                    else
                    {
                        await using var s = File.OpenRead(path);
                        var up = drive.Files.Create(new DriveFile { Name = name, Parents = [r.FolderId] }, s, Mime(name));
                        up.ChunkSize = 8 * 1024 * 1024;
                        var pr = await up.UploadAsync(ct);
                        if (pr.Status != UploadStatus.Completed) throw pr.Exception ?? new Exception("upload did not complete");
                        Interlocked.Increment(ref job.Uploaded); job.Log.Enqueue($"add       {name}");
                    }
                }
                catch (Exception e) { failed = true; job.Errors.Enqueue($"{name}: {e.Message}"); job.Log.Enqueue($"ERROR     {name}: {e.Message}"); }
                finally { Interlocked.Add(ref job.DoneBytes, size); Interlocked.Increment(ref job.DoneFiles); }
            });

            // replace = remove what this artwork's new set supersedes (only its own scene files, never the artwork itself)
            if (failed) continue;
            var keep = files.Select(Path.GetFileName).ToHashSet(StringComparer.Ordinal);
            var stale = remote.Values.Where(f => Regex.IsMatch(f.Name, $@"^{num}(-split)?__") && !keep.Contains(f.Name)).ToList();
            foreach (var f in stale)
            {
                try
                {
                    await drive.Files.Update(new DriveFile { Trashed = true }, f.Id).ExecuteAsync();
                    job.Trashed++; job.Log.Enqueue($"trash     {f.Name}");
                }
                catch (Exception e) { job.Errors.Enqueue($"trash {f.Name}: {e.Message}"); }
            }
        }
        job.Log.Enqueue($"{DateTime.Now:s} finished: added {job.Uploaded}, overwritten {job.Overwritten}, skipped {job.Skipped}, trashed {job.Trashed}, errors {job.Errors.Count}");
    }
}
