using System;
using System.IO;
using UnityEditor.Build;

// Unity не включает файлы из Assets/Retroarch/roms в билд. Кладём их в StreamingAssets билда
// по тому же пути, что записан в сцене: там их ищет RetroArchMuseumController.ResolvePath.
public sealed class RetroArchRomBuildProcessor : BuildPlayerProcessor
{
    private const string RomFolder = "Assets/Retroarch/roms";

    public override void PrepareForBuild(BuildPlayerContext context)
    {
        if (!Directory.Exists(RomFolder)) return;

        foreach (string file in Directory.GetFiles(RomFolder))
        {
            if (file.EndsWith(".meta", StringComparison.OrdinalIgnoreCase)) continue;
            context.AddAdditionalPathToStreamingAssets(file, RomFolder + "/" + Path.GetFileName(file));
        }
    }
}
