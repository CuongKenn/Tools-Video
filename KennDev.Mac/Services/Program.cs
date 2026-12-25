using System.Text.Json;
using KennDev.Core;
using KennDev.VideoTools.Models;
using KennDev.VideoTools.Services;

var output = Console.Out;
Console.SetOut(TextWriter.Null); // The core has its own console logger. Reserve stdout for JSON.
var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
void Send(object value) => output.WriteLine(JsonSerializer.Serialize(value, json));
void Log(object? sender, string message) => Send(new { status = message });

try
{
    var request = await JsonSerializer.DeserializeAsync<Request>(Console.OpenStandardInput(), json)
        ?? throw new ArgumentException("Thiếu yêu cầu.");
    var trends = new TrendAnalysisService();
    await using var hunter = new ContentHunterService(Environment.CurrentDirectory);
    hunter.LogMessage += Log;
    trends.LogMessage += Log;
    switch (request.Action)
    {
        case "biliInfo":
        case "biliDownload":
            var service = new BilibiliDownloadService();
            Config.COOKIE = request.Options.Cookie ?? "";
            if (request.Action == "biliInfo")
            {
                var info = await service.GetVideoInfoAsync(request.Url, request.Options.UseIntlApi);
                Send(new { text = $"{info.Title}\n{info.Author} · {info.PageCount} tập · {info.Duration} · {info.PublishDate:d}" });
                break;
            }
            var failures = new List<Exception>();
            service.PageFailed += (_, error) => failures.Add(error);
            service.LogMessage += (_, message) =>
            {
                if (!message.Contains(request.Url))
                    Send(new { status = message });
            };
            await service.DownloadAsync(request.Url, request.Folder, request.Options);
            if (failures.Count > 0)
                throw new InvalidOperationException(string.Join("\n", failures.Select(e => e.Message)));
            break;
        case "keywords":
            var keywords = await hunter.GetBilibiliHotKeywordsAsync();
            if (keywords.Count == 0)
                throw new InvalidOperationException("Bilibili chưa trả về từ khóa.");
            Send(new { keywords });
            break;
        case "hunt":
            var results = await hunter.HuntAllPlatformsAsync(request.Keyword, request.Hunt);
            var items = results.Videos.Where(v => v.ViewCount >= request.Hunt.MinViews)
                .Select(v => new {
                    title = v.Title, url = v.VideoUrl, description = v.Description, platform = v.Platform,
                    detail = $"{v.Platform} · {v.Author} · {v.ViewsDisplay} lượt xem · {v.DurationDisplay} · {v.ViralScore:F0} điểm"
                }).ToList();
            Send(new { items, text = $"Tìm thấy {items.Count} video" });
            break;
        case "trends":
            var videos = request.Platform == "TikTok"
                ? await trends.GetTikTokTrendingAsync(request.Country)
                : await trends.GetYouTubeTrendingAsync(request.Country);
            if (videos.Count == 0)
                throw new InvalidOperationException("Nền tảng chưa trả về video cho khu vực này.");
            var suggestions = await trends.GenerateContentSuggestionsAsync(videos, niche: request.Keyword);
            var sections = new List<string>();
            void Section(string title, IEnumerable<string> lines)
            {
                if (lines.Any()) sections.Add(title + "\n" + string.Join("\n", lines));
            }
            Section("Chủ đề", suggestions.TrendingTopics);
            Section("Ý tưởng", suggestions.ContentIdeas);
            Section("Mẫu tiêu đề", suggestions.TitlePatterns);
            Section("SEO", suggestions.SeoTips);
            foreach (var group in suggestions.PlatformTips) Section(group.Key, group.Value);
            Send(new { items = videos.Select(VideoRow), text = string.Join("\n\n", sections) });
            break;
        case "channel":
            var channel = request.Platform == "TikTok"
                ? await trends.AnalyzeTikTokChannelAsync(request.Url)
                : await trends.AnalyzeYouTubeChannelAsync(request.Url);
            if (channel.TotalVideos == 0 && channel.TopPerformingVideos.Count == 0)
                throw new InvalidOperationException("Không đọc được video công khai của kênh.");
            Send(new {
                items = channel.TopPerformingVideos.Select(VideoRow),
                text = $"{channel.ChannelName} · {channel.TotalVideos} video\n" +
                    $"Lượt xem trung bình {channel.AverageViewsFormatted} · Cao nhất {channel.MaxViewsFormatted}\n" +
                    $"Độ dài đề xuất {channel.OptimalDurationRange}\n" + string.Join("\n", channel.CommonTitlePatterns)
            });
            break;
        default:
            throw new ArgumentException("Tác vụ không hợp lệ.");
    }
    return 0;
}
catch (HttpRequestException error)
{
    Send(new { error = error.Message, httpStatus = (int?)error.StatusCode });
    return 1;
}
catch (Exception error)
{
    Send(new { error = error.Message });
    return 1;
}

static object VideoRow(TrendingVideo video) => new {
    title = video.Title, url = video.Url, description = video.Description,
    detail = $"{video.Channel} · {video.ViewCountFormatted} lượt xem · {video.LikeCountFormatted} thích · {video.DurationFormatted}"
};

internal sealed record Request
{
    public required string Action { get; init; }
    public string Url { get; init; } = "";
    public string Folder { get; init; } = "";
    public string Keyword { get; init; } = "";
    public string Country { get; init; } = "VN";
    public string Platform { get; init; } = "";
    public HuntOptions Hunt { get; init; } = new();
    public BilibiliDownloadOptions Options { get; init; } = new();
}
