using System;
using System.Linq;

namespace OpenUtau.Core.SynthV;

/// <summary>SynthV/Flat 声库常见的图标/头像和立绘/背景文件名。</summary>
public static class SynthVImageFiles
{
    public static readonly string[] AvatarStems = { "profile", "icon", "avatar", "character", "logo", "thumb" };

    public static readonly string[] PortraitStems = { "background", "portrait", "jacket", "cover", "illustration" };

    public static readonly string[] Extensions = { ".png", ".jpg", ".bmp", ".webp" };

    public static readonly string[] AvatarFileNames = Expand(AvatarStems);

    public static readonly string[] PortraitFileNames = Expand(PortraitStems);

    public static bool IsKnownImageFile(string fileName) =>
        AvatarFileNames.Contains(fileName, StringComparer.OrdinalIgnoreCase) ||
        PortraitFileNames.Contains(fileName, StringComparer.OrdinalIgnoreCase);

    private static string[] Expand(string[] stems) =>
        stems.SelectMany(stem => Extensions.Select(extension => stem + extension)).ToArray();
}
