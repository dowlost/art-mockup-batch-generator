using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using OpenCvSharp;

namespace ArtMockups;

/// <summary>
/// Read-only: matches artwork images found on Drive (via small thumbnails) against the local artworks
/// by a perceptual hash, and writes data/drive-match.json. Nothing is changed on Drive.
/// </summary>
public sealed class DriveMatcher(GoogleDriveAuth auth, DriveInventory inventory, AppPaths paths)
{
    static readonly Regex Candidate = new(@"^(?:\d{4}\.(?:png|jpe?g)|Natalino \d+\.(?:png|jpe?g)|IMPRESS[AÃ]O\b.*\.(?:png|jpe?g)|\d{4}_print\.(?:png|jpe?g))$", RegexOptions.IgnoreCase);
    static readonly Regex LocalName = new(@"^(\d{4})\.(png|jpe?g|webp)$", RegexOptions.IgnoreCase);
    public string FilePath => Path.Combine(paths.DataDir, "drive-match.json");

    /// <summary>64x64-cell luminance grid reduced to a 16x16 difference hash (256 bits).</summary>
    static bool[] Hash(Mat src)
    {
        using var gray = new Mat();
        Cv2.CvtColor(src, gray, src.Channels() == 1 ? ColorConversionCodes.GRAY2BGR : src.Channels() == 4 ? ColorConversionCodes.BGRA2GRAY : ColorConversionCodes.BGR2GRAY);
        using var small = new Mat();
        Cv2.Resize(gray.Channels() == 1 ? gray : gray, small, new OpenCvSharp.Size(17, 16), interpolation: InterpolationFlags.Area);
        var bits = new bool[256];
        for (var y = 0; y < 16; y++) for (var x = 0; x < 16; x++) bits[y * 16 + x] = small.At<byte>(y, x) > small.At<byte>(y, x + 1);
        return bits;
    }

    static int Dist(bool[] a, bool[] b) { var d = 0; for (var i = 0; i < a.Length; i++) if (a[i] != b[i]) d++; return d; }

    public async Task<object> RunAsync(CancellationToken ct)
    {
        // local artworks
        var folder = paths.Resolve(Path.Combine("data", "artworks"));
        var local = new Dictionary<string, bool[]>();
        foreach (var f in Directory.EnumerateFiles(Path.Combine(paths.DataDir, "artworks")))
        {
            var m = LocalName.Match(Path.GetFileName(f));
            if (!m.Success) continue;
            using var img = Cv2.ImRead(f, ImreadModes.Unchanged);
            if (!img.Empty()) local[m.Groups[1].Value] = Hash(img);
        }

        // drive candidates
        var inv = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(inventory.FilePath));
        var cands = inv.GetProperty("items").EnumerateArray()
            .Where(i => Candidate.IsMatch(i.GetProperty("name").GetString()!) && i.GetProperty("thumb").ValueKind == JsonValueKind.String)
            .Select(i => (id: i.GetProperty("id").GetString()!, path: i.GetProperty("path").GetString()!, name: i.GetProperty("name").GetString()!, thumb: i.GetProperty("thumb").GetString()!))
            .ToList();

        var token = await auth.AccessTokenAsync(ct);
        using var http = new HttpClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var gate = new SemaphoreSlim(6);
        var results = new System.Collections.Concurrent.ConcurrentBag<object>();

        await Task.WhenAll(cands.Select(async c =>
        {
            await gate.WaitAsync(ct);
            try
            {
                var url = Regex.Replace(c.thumb, @"=s\d+$", "=s512");
                byte[] bytes;
                try { bytes = await http.GetByteArrayAsync(url, ct); }
                catch (Exception e) { results.Add(new { c.path, c.id, error = e.Message }); return; }
                using var img = Cv2.ImDecode(bytes, ImreadModes.Unchanged);
                if (img.Empty()) { results.Add(new { c.path, c.id, error = "undecodable thumbnail" }); return; }
                var h = Hash(img);
                var ranked = local.Select(kv => (num: kv.Key, d: Dist(h, kv.Value))).OrderBy(x => x.d).Take(2).ToList();
                var nameNum = Regex.Match(c.name, @"^(\d{4})").Groups[1].Value;
                results.Add(new
                {
                    c.path, c.id, nameNumber = nameNum.Length == 0 ? null : nameNum,
                    best = ranked[0].num, bestDist = ranked[0].d, second = ranked.Count > 1 ? ranked[1].num : null, secondDist = ranked.Count > 1 ? ranked[1].d : (int?)null,
                });
            }
            finally { gate.Release(); }
        }));

        var list = results.ToList();
        File.WriteAllText(FilePath, JsonSerializer.Serialize(new { localCount = local.Count, candidates = cands.Count, results = list }, Json.Options));
        return new { localCount = local.Count, candidates = cands.Count, file = FilePath };
    }
}
