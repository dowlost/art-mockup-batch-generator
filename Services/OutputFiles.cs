using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace ArtMockups;

public static class OutputFiles
{
    public static string MockupPath(AppPaths paths, Scene scene, ArtPair art, string extension, bool loop = false)
    {
        var folder = ArtworkFolder(MockupPlan.ArtworkStem(scene, art));
        var name = Names.SafeFileStem(scene.Name) + (loop ? "_loop" : "") + extension;
        return Path.Combine(paths.OutputDir, folder, name);
    }

    public static string OriginalPath(AppPaths paths, string name) =>
        Path.Combine(paths.OutputDir, "_originais", name);

    static string ArtworkFolder(string stem)
    {
        var folder = stem.TrimEnd(' ', '.');
        if (folder.Length > 100 || folder != stem || folder.Length == 0)
            folder = folder[..Math.Min(80, folder.Length)] + "-" +
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(stem.ToUpperInvariant())))[..16];
        if (folder.Equals("_originais", StringComparison.OrdinalIgnoreCase) ||
            Regex.IsMatch(folder, @"^(CON|PRN|AUX|NUL|COM[0-9¹²³]|LPT[0-9¹²³])(?:\.|$)", RegexOptions.IgnoreCase))
            folder = "_" + folder;
        return folder;
    }

    public static void OrganizeExisting(AppPaths paths, IEnumerable<Scene> scenes)
    {
        var stems = scenes.Select(s => Names.SafeFileStem(s.Name))
            .OrderByDescending(name => name.Length).ToArray();
        MoveLegacyFiles(paths.OutputDir, stems, root: true);
        foreach (var stem in stems)
        {
            var directory = Path.Combine(paths.OutputDir, stem);
            if (Directory.Exists(directory) && MoveLegacyFiles(directory, [stem], root: false) &&
                !Directory.EnumerateFileSystemEntries(directory).Any())
                Directory.Delete(directory);
        }

        bool MoveLegacyFiles(string directory, string[] sceneStems, bool root)
        {
            var moved = false;
            foreach (var file in Directory.GetFiles(directory))
            {
                var name = Path.GetFileName(file);
                var extension = Path.GetExtension(name);
                var stem = Path.GetFileNameWithoutExtension(name);
                var isImage = ArtworkLibrary.IsImage(name);
                var isVideo = extension.Equals(".mp4", StringComparison.OrdinalIgnoreCase);
                if (!isImage && !isVideo || name.EndsWith(".tmp.mp4", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (root && isImage && stem.EndsWith("_original", StringComparison.OrdinalIgnoreCase))
                {
                    MovePreservingExisting(file, OriginalPath(paths, name));
                    moved = true;
                    continue;
                }

                var sceneFileStem = isVideo && stem.EndsWith("_loop", StringComparison.OrdinalIgnoreCase)
                    ? stem[..^5] : stem;
                var scene = sceneStems.FirstOrDefault(s => sceneFileStem.EndsWith("__" + s, StringComparison.OrdinalIgnoreCase));
                if (scene == null || sceneFileStem.Length <= scene.Length + 2)
                    continue;
                var artwork = sceneFileStem[..^(scene.Length + 2)];
                var target = Path.Combine(paths.OutputDir, ArtworkFolder(artwork), stem[(artwork.Length + 2)..] + extension);
                MovePreservingExisting(file, target);
                moved = true;
            }
            return moved;
        }
    }

    static void MovePreservingExisting(string source, string target)
    {
        var directory = Path.GetDirectoryName(target)!;
        Directory.CreateDirectory(directory);
        var stem = Path.GetFileNameWithoutExtension(target);
        var extension = Path.GetExtension(target);
        for (var suffix = 2; File.Exists(target); suffix++)
            target = Path.Combine(directory, $"{stem} ({suffix}){extension}");
        File.Move(source, target);
    }
}
