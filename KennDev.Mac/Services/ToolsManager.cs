namespace KennDev.VideoTools.Util;

internal static class ToolsManager
{
    public static string YtDlpPath => Find("yt-dlp");
    public static string FFmpegPath => Find("ffmpeg");

    private static string Find(string name) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Where(Path.IsPathFullyQualified)
            .Select(dir => Path.Combine(dir, name))
            .FirstOrDefault(File.Exists) ?? throw new FileNotFoundException($"Thiếu {name}. Chạy lại build-mac.command.");
}
