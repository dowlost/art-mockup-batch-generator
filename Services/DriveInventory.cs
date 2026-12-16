using System.Collections.Concurrent;
using System.Text.Json;
using Google.Apis.Drive.v3;

namespace ArtMockups;

public sealed record DriveItem(
    string Id, string Name, string Mime, long? Size, string? Md5, string? Modified,
    string? ParentId, string Path, int? Width, int? Height, string? Thumb);

/// <summary>Read-only crawl of a Drive folder tree into a flat list (written to data/drive-inventory.json).</summary>
public sealed class DriveInventory(GoogleDriveAuth auth, AppPaths paths)
{
    const string Folder = "application/vnd.google-apps.folder";
    const string Fields = "nextPageToken, files(id,name,mimeType,size,md5Checksum,modifiedTime,parents,thumbnailLink,imageMediaMetadata(width,height))";

    public string FilePath => Path.Combine(paths.DataDir, "drive-inventory.json");

    public async Task<List<DriveItem>> CrawlAsync(string rootId, CancellationToken ct)
    {
        using var drive = await auth.ConnectAsync(ct);
        var rootReq = drive.Files.Get(rootId);
        rootReq.Fields = "id,name,mimeType";
        var root = await rootReq.ExecuteAsync(ct);

        var items = new ConcurrentBag<DriveItem>();
        var queue = new Queue<(string id, string path)>();
        queue.Enqueue((root.Id, root.Name));
        var gate = new SemaphoreSlim(6);

        while (queue.Count > 0)
        {
            // one breadth-first level at a time, folders in parallel
            var level = new List<(string id, string path)>();
            while (queue.Count > 0) level.Add(queue.Dequeue());
            var found = new ConcurrentBag<(string id, string path)>();

            await Task.WhenAll(level.Select(async f =>
            {
                await gate.WaitAsync(ct);
                try
                {
                    string? page = null;
                    do
                    {
                        var req = drive.Files.List();
                        req.Q = $"'{f.id}' in parents and trashed = false";
                        req.Fields = Fields;
                        req.PageSize = 1000;
                        req.PageToken = page;
                        req.SupportsAllDrives = true;
                        req.IncludeItemsFromAllDrives = true;
                        var res = await req.ExecuteAsync(ct);
                        foreach (var x in res.Files)
                        {
                            var path = f.path + "/" + x.Name;
                            items.Add(new DriveItem(x.Id, x.Name, x.MimeType, x.Size, x.Md5Checksum,
                                x.ModifiedTimeRaw, f.id, path, x.ImageMediaMetadata?.Width, x.ImageMediaMetadata?.Height, x.ThumbnailLink));
                            if (x.MimeType == Folder) found.Add((x.Id, path));
                        }
                        page = res.NextPageToken;
                    } while (page != null);
                }
                finally { gate.Release(); }
            }));
            foreach (var f in found) queue.Enqueue(f);
        }

        var list = items.OrderBy(i => i.Path, StringComparer.OrdinalIgnoreCase).ToList();
        File.WriteAllText(FilePath, JsonSerializer.Serialize(new { root = new { root.Id, root.Name }, takenAt = DateTime.UtcNow, items = list }, Json.Options));
        return list;
    }
}
