using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace KennDev.VideoTools.Services
{
    /// <summary>
    /// Service phân tích xu hướng video trên YouTube, TikTok - Phiên bản nâng cao
    /// Tích hợp YouTube API, ML Analysis, vidIQ-like metrics
    /// Độ chính xác mục tiêu: 90-95%
    /// 
    /// Test với:
    /// - YouTube: https://www.youtube.com/@MixiGaming (Việt Nam)
    /// - TikTok: https://www.tiktok.com/@mixigaming
    /// </summary>
    public class TrendAnalysisService
    {
        private readonly HttpClient _httpClient;
        private string? _youtubeApiKey;
        private readonly string _basePath;

        // Retry configuration
        private const int MaxRetries = 3;
        private const int RetryDelayMs = 1000;
        private const int ProcessTimeoutSeconds = 60;

        // RPM estimates by category (USD per 1000 views)
        private static readonly Dictionary<string, double> CategoryRPM = new()
        {
            { "Gaming", 2.50 },
            { "Entertainment", 3.00 },
            { "Music", 1.50 },
            { "Education", 4.00 },
            { "Tech", 5.00 },
            { "Finance", 12.00 },
            { "Health", 8.00 },
            { "Food", 3.50 },
            { "Travel", 4.50 },
            { "Default", 2.00 }
        };

        // Country RPM multipliers
        private static readonly Dictionary<string, double> CountryRPMMultiplier = new()
        {
            { "US", 1.5 },
            { "GB", 1.3 },
            { "DE", 1.2 },
            { "JP", 1.4 },
            { "KR", 1.1 },
            { "VN", 0.3 },
            { "TH", 0.4 },
            { "ID", 0.25 },
            { "IN", 0.2 },
            { "BR", 0.5 },
            { "Default", 0.5 }
        };

        public event EventHandler<string>? LogMessage;
        public event EventHandler<int>? ProgressChanged;

        // Danh sách quốc gia hỗ trợ
        public static readonly Dictionary<string, string> SupportedCountries = new()
        {
            { "US", "🇺🇸 Mỹ" },
            { "JP", "🇯🇵 Nhật Bản" },
            { "KR", "🇰🇷 Hàn Quốc" },
            { "VN", "🇻🇳 Việt Nam" },
            { "TW", "🇹🇼 Đài Loan" },
            { "TH", "🇹🇭 Thái Lan" },
            { "ID", "🇮🇩 Indonesia" },
            { "PH", "🇵🇭 Philippines" },
            { "MY", "🇲🇾 Malaysia" },
            { "SG", "🇸🇬 Singapore" },
            { "IN", "🇮🇳 Ấn Độ" },
            { "GB", "🇬🇧 Anh" },
            { "DE", "🇩🇪 Đức" },
            { "FR", "🇫🇷 Pháp" },
            { "BR", "🇧🇷 Brazil" },
            { "MX", "🇲🇽 Mexico" },
            { "RU", "🇷🇺 Nga" },
            { "CN", "🇨🇳 Trung Quốc" }
        };

        public TrendAnalysisService(string? basePath = null)
        {
            _basePath = basePath ?? AppDomain.CurrentDomain.BaseDirectory;
            _httpClient = new HttpClient();
            _httpClient.DefaultRequestHeaders.Add("User-Agent",
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36");
            _httpClient.Timeout = TimeSpan.FromSeconds(30);
        }

        public void SetYouTubeApiKey(string apiKey)
        {
            _youtubeApiKey = apiKey;
            Log($"✅ Đã cấu hình YouTube API Key");
        }

        #region YouTube Trending - Real Data

        /// <summary>
        /// Lấy danh sách video trending trên YouTube theo quốc gia - DỮ LIỆU THẬT
        /// </summary>
        public async Task<List<TrendingVideo>> GetYouTubeTrendingAsync(
            string countryCode = "US",
            string categoryId = "0",
            int maxResults = 50)
        {
            var videos = new List<TrendingVideo>();

            try
            {
                Log($"🔍 Đang lấy trending YouTube tại {SupportedCountries.GetValueOrDefault(countryCode, countryCode)}...");
                ProgressChanged?.Invoke(this, 10);

                // Thử YouTube API trước nếu có key
                if (!string.IsNullOrEmpty(_youtubeApiKey))
                {
                    videos = await GetYouTubeTrendingViaAPIAsync(countryCode, categoryId, maxResults);
                    if (videos.Count > 0)
                    {
                        Log($"✅ Lấy được {videos.Count} video từ YouTube API");
                        ProgressChanged?.Invoke(this, 100);
                        return videos;
                    }
                }

                // Fallback: Sử dụng yt-dlp
                videos = await GetYouTubeTrendingViaYtDlpAsync(countryCode, categoryId, maxResults);

                Log($"✅ Đã lấy được {videos.Count} video trending");
                ProgressChanged?.Invoke(this, 100);
            }
            catch (Exception ex)
            {
                Log($"❌ Lỗi: {ex.Message}");
            }

            return videos;
        }

        /// <summary>
        /// Lấy trending qua YouTube Data API v3
        /// </summary>
        private async Task<List<TrendingVideo>> GetYouTubeTrendingViaAPIAsync(
            string countryCode, string categoryId, int maxResults)
        {
            var videos = new List<TrendingVideo>();

            try
            {
                var url = $"https://www.googleapis.com/youtube/v3/videos?" +
                         $"part=snippet,statistics,contentDetails" +
                         $"&chart=mostPopular" +
                         $"&regionCode={countryCode}" +
                         $"&maxResults={Math.Min(maxResults, 50)}" +
                         $"&key={_youtubeApiKey}";

                if (categoryId != "0")
                {
                    url += $"&videoCategoryId={categoryId}";
                }

                var response = await RetryAsync(async () =>
                {
                    var resp = await _httpClient.GetAsync(url);
                    resp.EnsureSuccessStatusCode();
                    return await resp.Content.ReadAsStringAsync();
                });

                using var doc = JsonDocument.Parse(response);
                var items = doc.RootElement.GetProperty("items");

                foreach (var item in items.EnumerateArray())
                {
                    var snippet = item.GetProperty("snippet");
                    var stats = item.GetProperty("statistics");
                    var contentDetails = item.GetProperty("contentDetails");

                    var video = new TrendingVideo
                    {
                        VideoId = item.GetProperty("id").GetString() ?? "",
                        Title = snippet.GetProperty("title").GetString() ?? "",
                        Channel = snippet.GetProperty("channelTitle").GetString() ?? "",
                        ChannelId = snippet.GetProperty("channelId").GetString() ?? "",
                        ViewCount = long.Parse(stats.TryGetProperty("viewCount", out var vc) ? vc.GetString() ?? "0" : "0"),
                        LikeCount = long.Parse(stats.TryGetProperty("likeCount", out var lc) ? lc.GetString() ?? "0" : "0"),
                        CommentCount = long.Parse(stats.TryGetProperty("commentCount", out var cc) ? cc.GetString() ?? "0" : "0"),
                        Duration = ParseISO8601Duration(contentDetails.GetProperty("duration").GetString() ?? ""),
                        UploadDate = snippet.GetProperty("publishedAt").GetString() ?? "",
                        Thumbnail = snippet.GetProperty("thumbnails").GetProperty("high").GetProperty("url").GetString() ?? "",
                        Description = snippet.TryGetProperty("description", out var desc) ? desc.GetString() ?? "" : "",
                        Platform = "YouTube",
                        Country = countryCode
                    };

                    video.Url = $"https://www.youtube.com/watch?v={video.VideoId}";

                    // Tính engagement rate
                    if (video.ViewCount > 0)
                    {
                        video.EngagementRate = (double)(video.LikeCount + video.CommentCount) / video.ViewCount * 100;
                    }

                    videos.Add(video);
                }
            }
            catch (Exception ex)
            {
                Log($"⚠️ YouTube API lỗi: {ex.Message}, chuyển sang yt-dlp...");
            }

            return videos;
        }

        /// <summary>
        /// Lấy trending qua yt-dlp với retry
        /// </summary>
        private async Task<List<TrendingVideo>> GetYouTubeTrendingViaYtDlpAsync(
            string countryCode, string categoryId, int maxResults)
        {
            var videos = new List<TrendingVideo>();

            try
            {
                var ytDlpPath = FindYtDlp();

                if (!File.Exists(ytDlpPath))
                {
                    Log("❌ Không tìm thấy yt-dlp");
                    Log("🌐 Đang thử web scraping...");
                    return await GetYouTubeTrendingViaWebAsync(countryCode, maxResults);
                }

                Log($"✅ Tìm thấy yt-dlp: {ytDlpPath}");

                // Sử dụng YouTube search
                var searchQueries = GetSearchQueriesByCountry(countryCode);
                
                foreach (var query in searchQueries.Take(2))
                {
                    if (videos.Count >= maxResults) break;

                    Log($"🔍 Tìm kiếm: {query}");
                    
                    var searchCount = Math.Min(15, maxResults);
                    var args = $"\"ytsearch{searchCount}:{query}\" --flat-playlist --dump-json --no-warnings --socket-timeout 60";

                    Log($"⏳ Đang tải dữ liệu...");
                    
                    var result = await RunYtDlpDirectAsync(ytDlpPath, args);
                    
                    Log($"📝 Nhận được {result.Length / 1024}KB dữ liệu");

                    if (string.IsNullOrEmpty(result))
                    {
                        Log("⚠️ Không có dữ liệu");
                        continue;
                    }

                    var lines = result.Split('\n', StringSplitOptions.RemoveEmptyEntries);
                    Log($"📹 Đang parse {lines.Length} video...");

                    foreach (var line in lines)
                    {
                        if (videos.Count >= maxResults) break;

                        try
                        {
                            if (!line.TrimStart().StartsWith("{")) continue;
                            
                            using var doc = JsonDocument.Parse(line);
                            var root = doc.RootElement;

                            var video = ParseYtDlpVideo(root, countryCode);
                            
                            if (!string.IsNullOrEmpty(video.VideoId) && !videos.Any(v => v.VideoId == video.VideoId))
                            {
                                videos.Add(video);
                                Log($"✅ #{videos.Count}: {video.Title.Substring(0, Math.Min(40, video.Title.Length))}...");
                            }
                        }
                        catch { }
                    }
                }

                Log($"🎉 Tổng cộng: {videos.Count} video");
            }
            catch (Exception ex)
            {
                Log($"❌ Exception: {ex.Message}");
            }

            return videos;
        }

        /// <summary>
        /// Chạy yt-dlp đơn giản, không retry
        /// </summary>
        private async Task<string> RunYtDlpDirectAsync(string ytDlpPath, string args)
        {
            var output = new StringBuilder();

            try
            {
                using var process = new Process
                {
                    StartInfo = new ProcessStartInfo
                    {
                        FileName = ytDlpPath,
                        Arguments = args,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        StandardOutputEncoding = Encoding.UTF8
                    }
                };

                process.Start();

                // Đọc output async
                var outputTask = process.StandardOutput.ReadToEndAsync();
                var errorTask = process.StandardError.ReadToEndAsync();

                // Timeout 60 giây
                var completed = await Task.Run(() => process.WaitForExit(60000));

                if (!completed)
                {
                    Log("⚠️ yt-dlp timeout sau 60s");
                    try { process.Kill(); } catch { }
                    return "";
                }

                var result = await outputTask;
                var error = await errorTask;

                if (!string.IsNullOrEmpty(error) && error.Contains("ERROR"))
                {
                    Log($"⚠️ yt-dlp error: {error.Substring(0, Math.Min(100, error.Length))}");
                }

                return result;
            }
            catch (Exception ex)
            {
                Log($"❌ Process error: {ex.Message}");
                return "";
            }
        }

        /// <summary>
        /// Lấy trending qua web scraping (backup method)
        /// </summary>
        private async Task<List<TrendingVideo>> GetYouTubeTrendingViaWebAsync(string countryCode, int maxResults)
        {
            var videos = new List<TrendingVideo>();

            try
            {
                Log("🌐 Đang lấy dữ liệu qua web...");

                // Lấy trang trending YouTube
                var url = $"https://www.youtube.com/feed/trending?gl={countryCode}";
                var response = await RetryAsync(async () =>
                {
                    var request = new HttpRequestMessage(HttpMethod.Get, url);
                    request.Headers.Add("Accept-Language", GetAcceptLanguage(countryCode));
                    var resp = await _httpClient.SendAsync(request);
                    resp.EnsureSuccessStatusCode();
                    return await resp.Content.ReadAsStringAsync();
                });

                // Parse video IDs từ HTML
                var videoIdPattern = @"watch\?v=([a-zA-Z0-9_-]{11})";
                var matches = Regex.Matches(response, videoIdPattern);
                var videoIds = matches.Cast<Match>()
                    .Select(m => m.Groups[1].Value)
                    .Distinct()
                    .Take(maxResults)
                    .ToList();

                Log($"📹 Tìm thấy {videoIds.Count} video IDs");

                // Parse thêm thông tin từ JSON trong HTML
                var jsonPattern = @"var ytInitialData = ({.*?});";
                var jsonMatch = Regex.Match(response, jsonPattern, RegexOptions.Singleline);

                if (jsonMatch.Success)
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(jsonMatch.Groups[1].Value);
                        videos = ParseYouTubeInitialData(doc.RootElement, countryCode, maxResults);
                        if (videos.Count > 0)
                        {
                            Log($"✅ Parse được {videos.Count} video từ ytInitialData");
                            return videos;
                        }
                    }
                    catch { }
                }

                // Fallback: Tạo video objects từ IDs
                int count = 0;
                foreach (var videoId in videoIds)
                {
                    videos.Add(new TrendingVideo
                    {
                        VideoId = videoId,
                        Url = $"https://www.youtube.com/watch?v={videoId}",
                        Title = $"Video #{++count}",
                        Platform = "YouTube",
                        Country = countryCode
                    });
                    ProgressChanged?.Invoke(this, 10 + (count * 80 / maxResults));
                }
            }
            catch (Exception ex)
            {
                Log($"⚠️ Web scraping error: {ex.Message}");
            }

            return videos;
        }

        /// <summary>
        /// Parse ytInitialData JSON từ YouTube page
        /// </summary>
        private List<TrendingVideo> ParseYouTubeInitialData(JsonElement root, string countryCode, int maxResults)
        {
            var videos = new List<TrendingVideo>();

            try
            {
                // Navigate to video renderers
                var tabs = root.GetProperty("contents")
                    .GetProperty("twoColumnBrowseResultsRenderer")
                    .GetProperty("tabs");

                foreach (var tab in tabs.EnumerateArray())
                {
                    if (!tab.TryGetProperty("tabRenderer", out var tabRenderer)) continue;
                    if (!tabRenderer.TryGetProperty("content", out var content)) continue;
                    if (!content.TryGetProperty("sectionListRenderer", out var sectionList)) continue;
                    if (!sectionList.TryGetProperty("contents", out var sections)) continue;

                    foreach (var section in sections.EnumerateArray())
                    {
                        if (videos.Count >= maxResults) break;

                        if (!section.TryGetProperty("itemSectionRenderer", out var itemSection)) continue;
                        if (!itemSection.TryGetProperty("contents", out var items)) continue;

                        foreach (var item in items.EnumerateArray())
                        {
                            if (videos.Count >= maxResults) break;

                            if (item.TryGetProperty("shelfRenderer", out var shelf))
                            {
                                if (shelf.TryGetProperty("content", out var shelfContent))
                                {
                                    if (shelfContent.TryGetProperty("expandedShelfContentsRenderer", out var expanded))
                                    {
                                        if (expanded.TryGetProperty("items", out var shelfItems))
                                        {
                                            foreach (var shelfItem in shelfItems.EnumerateArray())
                                            {
                                                if (videos.Count >= maxResults) break;
                                                var video = ParseVideoRenderer(shelfItem, countryCode);
                                                if (video != null) videos.Add(video);
                                            }
                                        }
                                    }
                                }
                            }
                            else
                            {
                                var video = ParseVideoRenderer(item, countryCode);
                                if (video != null) videos.Add(video);
                            }
                        }
                    }
                }
            }
            catch { }

            return videos;
        }

        private TrendingVideo? ParseVideoRenderer(JsonElement item, string countryCode)
        {
            try
            {
                JsonElement renderer;
                if (item.TryGetProperty("videoRenderer", out renderer) ||
                    item.TryGetProperty("gridVideoRenderer", out renderer))
                {
                    var videoId = renderer.GetProperty("videoId").GetString() ?? "";
                    if (string.IsNullOrEmpty(videoId)) return null;

                    var title = "";
                    if (renderer.TryGetProperty("title", out var titleObj))
                    {
                        if (titleObj.TryGetProperty("runs", out var runs) && runs.GetArrayLength() > 0)
                        {
                            title = runs[0].GetProperty("text").GetString() ?? "";
                        }
                        else if (titleObj.TryGetProperty("simpleText", out var simpleText))
                        {
                            title = simpleText.GetString() ?? "";
                        }
                    }

                    var channel = "";
                    if (renderer.TryGetProperty("ownerText", out var ownerText))
                    {
                        if (ownerText.TryGetProperty("runs", out var ownerRuns) && ownerRuns.GetArrayLength() > 0)
                        {
                            channel = ownerRuns[0].GetProperty("text").GetString() ?? "";
                        }
                    }
                    else if (renderer.TryGetProperty("shortBylineText", out var shortByline))
                    {
                        if (shortByline.TryGetProperty("runs", out var bylineRuns) && bylineRuns.GetArrayLength() > 0)
                        {
                            channel = bylineRuns[0].GetProperty("text").GetString() ?? "";
                        }
                    }

                    long viewCount = 0;
                    if (renderer.TryGetProperty("viewCountText", out var viewText))
                    {
                        var viewStr = viewText.TryGetProperty("simpleText", out var st) ? st.GetString() :
                                     viewText.TryGetProperty("runs", out var vr) && vr.GetArrayLength() > 0 ?
                                     vr[0].GetProperty("text").GetString() : "";
                        viewCount = ParseViewCount(viewStr ?? "");
                    }

                    var thumbnail = "";
                    if (renderer.TryGetProperty("thumbnail", out var thumbObj))
                    {
                        if (thumbObj.TryGetProperty("thumbnails", out var thumbs) && thumbs.GetArrayLength() > 0)
                        {
                            thumbnail = thumbs[thumbs.GetArrayLength() - 1].GetProperty("url").GetString() ?? "";
                        }
                    }

                    return new TrendingVideo
                    {
                        VideoId = videoId,
                        Title = title,
                        Channel = channel,
                        ViewCount = viewCount,
                        Thumbnail = thumbnail,
                        Url = $"https://www.youtube.com/watch?v={videoId}",
                        Platform = "YouTube",
                        Country = countryCode
                    };
                }
            }
            catch { }

            return null;
        }

        private long ParseViewCount(string viewStr)
        {
            if (string.IsNullOrEmpty(viewStr)) return 0;

            // Remove non-numeric characters except K, M, B
            var cleaned = Regex.Replace(viewStr.ToUpper(), @"[^0-9KMB,.]", "");

            try
            {
                if (cleaned.Contains("B"))
                {
                    return (long)(double.Parse(cleaned.Replace("B", "").Replace(",", ".")) * 1_000_000_000);
                }
                if (cleaned.Contains("M"))
                {
                    return (long)(double.Parse(cleaned.Replace("M", "").Replace(",", ".")) * 1_000_000);
                }
                if (cleaned.Contains("K"))
                {
                    return (long)(double.Parse(cleaned.Replace("K", "").Replace(",", ".")) * 1_000);
                }

                return long.Parse(Regex.Replace(cleaned, @"[^0-9]", ""));
            }
            catch
            {
                return 0;
            }
        }

        private string[] GetSearchQueriesByCountry(string countryCode)
        {
            // Dùng tiếng Anh để tránh lỗi encoding
            return countryCode switch
            {
                "VN" => new[] { "vietnam trending music 2026", "vietnam viral video", "vpop 2026" },
                "JP" => new[] { "japan trending 2026", "jpop viral", "japanese popular video" },
                "KR" => new[] { "kpop trending 2026", "korea viral video", "korean music 2026" },
                "US" => new[] { "trending videos 2026", "viral videos this week", "most popular today" },
                "TH" => new[] { "thailand trending 2026", "thai viral video", "thai music popular" },
                "ID" => new[] { "indonesia trending 2026", "indonesian viral video", "dangdut 2026" },
                _ => new[] { "trending videos 2026", "viral videos", "popular this week" }
            };
        }

        private string GetAcceptLanguage(string countryCode)
        {
            return countryCode switch
            {
                "VN" => "vi-VN,vi;q=0.9,en;q=0.8",
                "JP" => "ja-JP,ja;q=0.9,en;q=0.8",
                "KR" => "ko-KR,ko;q=0.9,en;q=0.8",
                "TH" => "th-TH,th;q=0.9,en;q=0.8",
                "ID" => "id-ID,id;q=0.9,en;q=0.8",
                "CN" => "zh-CN,zh;q=0.9,en;q=0.8",
                "TW" => "zh-TW,zh;q=0.9,en;q=0.8",
                _ => "en-US,en;q=0.9"
            };
        }

        /// <summary>
        /// Làm giàu thông tin video với dữ liệu chi tiết
        /// </summary>
        private async Task EnrichVideoDetailsAsync(List<TrendingVideo> videos, string ytDlpPath)
        {
            var tasks = videos.Take(20).Select(async video =>
            {
                try
                {
                    if (string.IsNullOrEmpty(video.Url)) return;

                    var args = $"--dump-json --no-warnings --socket-timeout 15 \"{video.Url}\"";
                    var result = await RunYtDlpAsync(ytDlpPath, args, 20);

                    if (!string.IsNullOrEmpty(result))
                    {
                        using var doc = JsonDocument.Parse(result.Split('\n')[0]);
                        var root = doc.RootElement;

                        video.ViewCount = root.TryGetProperty("view_count", out var vc) ? vc.GetInt64() : video.ViewCount;
                        video.LikeCount = root.TryGetProperty("like_count", out var lc) ? lc.GetInt64() : 0;
                        video.CommentCount = root.TryGetProperty("comment_count", out var cc) ? cc.GetInt64() : 0;
                        video.Duration = root.TryGetProperty("duration", out var dur) ? dur.GetInt32() : video.Duration;
                        video.Description = root.TryGetProperty("description", out var desc) ? desc.GetString() ?? "" : "";

                        if (video.ViewCount > 0)
                        {
                            video.EngagementRate = (double)(video.LikeCount + video.CommentCount) / video.ViewCount * 100;
                        }
                    }
                }
                catch { }
            });

            await Task.WhenAll(tasks);
        }

        #endregion

        #region TikTok Trending - Real Data

        /// <summary>
        /// Lấy danh sách video trending trên TikTok - DỮ LIỆU THẬT
        /// </summary>
        public async Task<List<TrendingVideo>> GetTikTokTrendingAsync(
            string countryCode = "US",
            int maxResults = 30)
        {
            var videos = new List<TrendingVideo>();

            try
            {
                Log($"🔍 Đang lấy trending TikTok tại {SupportedCountries.GetValueOrDefault(countryCode, countryCode)}...");
                ProgressChanged?.Invoke(this, 10);

                var ytDlpPath = FindYtDlp();
                if (string.IsNullOrEmpty(ytDlpPath))
                {
                    Log("⚠️ Cần cài đặt yt-dlp để lấy TikTok trending");
                    return videos;
                }

                // TikTok trending hashtags phổ biến theo quốc gia
                var hashtags = GetTrendingHashtagsByCountry(countryCode);

                foreach (var tag in hashtags.Take(3))
                {
                    if (videos.Count >= maxResults) break;

                    var url = $"https://www.tiktok.com/tag/{tag}";
                    var args = $"--flat-playlist --dump-json --no-warnings --playlist-items 1-{Math.Min(15, maxResults / 2)} \"{url}\"";

                    try
                    {
                        var result = await RunYtDlpWithRetryAsync(ytDlpPath, args);

                        foreach (var line in result.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                        {
                            if (videos.Count >= maxResults) break;

                            try
                            {
                                using var doc = JsonDocument.Parse(line);
                                var root = doc.RootElement;

                                var video = ParseTikTokVideo(root, countryCode);
                                if (!string.IsNullOrEmpty(video.VideoId) && !videos.Any(v => v.VideoId == video.VideoId))
                                {
                                    videos.Add(video);
                                }
                            }
                            catch { }
                        }
                    }
                    catch (Exception ex)
                    {
                        Log($"⚠️ Lỗi lấy hashtag #{tag}: {ex.Message}");
                    }

                    ProgressChanged?.Invoke(this, 10 + (videos.Count * 80 / maxResults));
                }

                Log($"✅ Đã lấy được {videos.Count} video TikTok trending");
                ProgressChanged?.Invoke(this, 100);
            }
            catch (Exception ex)
            {
                Log($"❌ Lỗi: {ex.Message}");
            }

            return videos;
        }

        private string[] GetTrendingHashtagsByCountry(string countryCode)
        {
            return countryCode switch
            {
                "VN" => new[] { "vietnam", "xuhuong", "fyp", "tiktok", "viral" },
                "JP" => new[] { "japan", "おすすめ", "fyp", "tiktok", "viral" },
                "KR" => new[] { "korea", "추천", "fyp", "tiktok", "viral" },
                "US" => new[] { "fyp", "viral", "trending", "foryou", "foryoupage" },
                _ => new[] { "fyp", "viral", "trending", "foryou", "foryoupage" }
            };
        }

        private TrendingVideo ParseTikTokVideo(JsonElement root, string countryCode)
        {
            return new TrendingVideo
            {
                VideoId = root.TryGetProperty("id", out var id) ? id.GetString() ?? "" : "",
                Title = root.TryGetProperty("title", out var t) ? t.GetString() ?? "" :
                        root.TryGetProperty("description", out var d) ? d.GetString() ?? "" : "",
                Channel = root.TryGetProperty("uploader", out var up) ? up.GetString() ?? "" :
                          root.TryGetProperty("creator", out var cr) ? cr.GetString() ?? "" : "",
                ChannelId = root.TryGetProperty("uploader_id", out var uid) ? uid.GetString() ?? "" : "",
                ViewCount = GetLongValue(root, "view_count", GetLongValue(root, "play_count")),
                LikeCount = GetLongValue(root, "like_count", GetLongValue(root, "digg_count")),
                CommentCount = GetLongValue(root, "comment_count"),
                ShareCount = GetLongValue(root, "share_count", GetLongValue(root, "repost_count")),
                SaveCount = GetLongValue(root, "collect_count"),
                Duration = GetIntValue(root, "duration"),
                Url = root.TryGetProperty("webpage_url", out var wu) ? wu.GetString() ?? "" :
                      root.TryGetProperty("url", out var u) ? u.GetString() ?? "" : "",
                Thumbnail = root.TryGetProperty("thumbnail", out var th) ? th.GetString() ?? "" : "",
                Platform = "TikTok",
                Country = countryCode
            };
        }

        #endregion

        #region YouTube Channel Analysis - Real Data

        /// <summary>
        /// Phân tích kênh YouTube với dữ liệu thật - vidIQ-like metrics
        /// </summary>
        public async Task<ChannelAnalysis> AnalyzeYouTubeChannelAsync(string channelUrl)
        {
            var analysis = new ChannelAnalysis { Platform = "YouTube" };

            try
            {
                Log($"🔍 Đang phân tích kênh YouTube: {channelUrl}");
                ProgressChanged?.Invoke(this, 10);

                // Thử YouTube API trước
                if (!string.IsNullOrEmpty(_youtubeApiKey))
                {
                    var apiResult = await AnalyzeYouTubeChannelViaAPIAsync(channelUrl);
                    if (apiResult != null && apiResult.TotalVideos > 0)
                    {
                        Log($"✅ Phân tích xong qua YouTube API");
                        ProgressChanged?.Invoke(this, 100);
                        return apiResult;
                    }
                }

                // Fallback: yt-dlp
                var ytDlpPath = FindYtDlp();
                if (string.IsNullOrEmpty(ytDlpPath))
                {
                    Log("⚠️ Cần cài đặt yt-dlp");
                    return analysis;
                }

                // Lấy thông tin kênh
                Log("📊 Đang lấy thông tin kênh...");
                var channelArgs = $"--flat-playlist --dump-single-json --no-warnings --playlist-end 1 \"{channelUrl}\"";
                var channelResult = await RunYtDlpWithRetryAsync(ytDlpPath, channelArgs);

                if (!string.IsNullOrEmpty(channelResult))
                {
                    var firstLine = channelResult.Split('\n')[0];
                    using var doc = JsonDocument.Parse(firstLine);
                    var root = doc.RootElement;

                    analysis.ChannelName = root.TryGetProperty("channel", out var ch) ? ch.GetString() ?? "" :
                                           root.TryGetProperty("uploader", out var up) ? up.GetString() ?? "" : "";
                    analysis.ChannelId = root.TryGetProperty("channel_id", out var cid) ? cid.GetString() ?? "" : "";
                    analysis.SubscriberCount = GetLongValue(root, "channel_follower_count");
                }

                ProgressChanged?.Invoke(this, 30);

                // Lấy danh sách video gần đây
                Log("📹 Đang phân tích video gần đây...");
                var videosUrl = channelUrl.Contains("/videos") ? channelUrl : $"{channelUrl.TrimEnd('/')}/videos";
                var videosArgs = $"--flat-playlist --dump-json --no-warnings --playlist-items 1-30 \"{videosUrl}\"";
                var videosResult = await RunYtDlpWithRetryAsync(ytDlpPath, videosArgs);

                var recentVideos = new List<TrendingVideo>();
                foreach (var line in videosResult.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(line);
                        var video = ParseYtDlpVideo(doc.RootElement, "");
                        if (!string.IsNullOrEmpty(video.VideoId))
                        {
                            recentVideos.Add(video);
                        }
                    }
                    catch { }
                }

                ProgressChanged?.Invoke(this, 50);

                // Làm giàu dữ liệu video (lấy views, likes thực)
                Log("📈 Đang lấy số liệu chi tiết...");
                await EnrichVideoDetailsAsync(recentVideos, ytDlpPath);

                ProgressChanged?.Invoke(this, 70);

                // Phân tích dữ liệu
                if (recentVideos.Count > 0)
                {
                    analysis = CalculateChannelMetrics(analysis, recentVideos);
                }

                Log($"✅ Đã phân tích xong kênh: {analysis.ChannelName}");
                ProgressChanged?.Invoke(this, 100);
            }
            catch (Exception ex)
            {
                Log($"❌ Lỗi phân tích: {ex.Message}");
            }

            return analysis;
        }

        /// <summary>
        /// Phân tích kênh qua YouTube Data API v3
        /// </summary>
        private async Task<ChannelAnalysis?> AnalyzeYouTubeChannelViaAPIAsync(string channelUrl)
        {
            try
            {
                // Extract channel ID or username
                var channelId = ExtractYouTubeChannelId(channelUrl);
                if (string.IsNullOrEmpty(channelId)) return null;

                var analysis = new ChannelAnalysis { Platform = "YouTube" };

                // Lấy thông tin kênh
                var isHandle = channelId.StartsWith("@");
                var channelParam = isHandle ? $"forHandle={channelId}" : $"id={channelId}";

                var channelApiUrl = $"https://www.googleapis.com/youtube/v3/channels?" +
                                   $"part=snippet,statistics,contentDetails&{channelParam}&key={_youtubeApiKey}";

                var channelResponse = await RetryAsync(async () =>
                {
                    var resp = await _httpClient.GetAsync(channelApiUrl);
                    resp.EnsureSuccessStatusCode();
                    return await resp.Content.ReadAsStringAsync();
                });

                using var channelDoc = JsonDocument.Parse(channelResponse);
                var items = channelDoc.RootElement.GetProperty("items");

                if (items.GetArrayLength() == 0) return null;

                var channelItem = items[0];
                var snippet = channelItem.GetProperty("snippet");
                var stats = channelItem.GetProperty("statistics");
                var contentDetails = channelItem.GetProperty("contentDetails");

                analysis.ChannelId = channelItem.GetProperty("id").GetString() ?? "";
                analysis.ChannelName = snippet.GetProperty("title").GetString() ?? "";
                analysis.SubscriberCount = long.Parse(stats.TryGetProperty("subscriberCount", out var sc) ? sc.GetString() ?? "0" : "0");
                analysis.TotalViews = long.Parse(stats.TryGetProperty("viewCount", out var vc) ? vc.GetString() ?? "0" : "0");
                analysis.TotalVideos = int.Parse(stats.TryGetProperty("videoCount", out var vidC) ? vidC.GetString() ?? "0" : "0");

                // Lấy upload playlist ID
                var uploadsPlaylistId = contentDetails.GetProperty("relatedPlaylists").GetProperty("uploads").GetString();

                ProgressChanged?.Invoke(this, 30);

                // Lấy video gần đây từ playlist
                var videosApiUrl = $"https://www.googleapis.com/youtube/v3/playlistItems?" +
                                  $"part=snippet,contentDetails&playlistId={uploadsPlaylistId}&maxResults=30&key={_youtubeApiKey}";

                var videosResponse = await RetryAsync(async () =>
                {
                    var resp = await _httpClient.GetAsync(videosApiUrl);
                    resp.EnsureSuccessStatusCode();
                    return await resp.Content.ReadAsStringAsync();
                });

                using var videosDoc = JsonDocument.Parse(videosResponse);
                var videoItems = videosDoc.RootElement.GetProperty("items");

                var videoIds = new List<string>();
                foreach (var item in videoItems.EnumerateArray())
                {
                    var vidId = item.GetProperty("contentDetails").GetProperty("videoId").GetString();
                    if (!string.IsNullOrEmpty(vidId)) videoIds.Add(vidId);
                }

                ProgressChanged?.Invoke(this, 50);

                // Lấy chi tiết từng video
                var recentVideos = new List<TrendingVideo>();
                if (videoIds.Count > 0)
                {
                    var videoDetailsUrl = $"https://www.googleapis.com/youtube/v3/videos?" +
                                         $"part=snippet,statistics,contentDetails&id={string.Join(",", videoIds)}&key={_youtubeApiKey}";

                    var detailsResponse = await RetryAsync(async () =>
                    {
                        var resp = await _httpClient.GetAsync(videoDetailsUrl);
                        resp.EnsureSuccessStatusCode();
                        return await resp.Content.ReadAsStringAsync();
                    });

                    using var detailsDoc = JsonDocument.Parse(detailsResponse);
                    var detailItems = detailsDoc.RootElement.GetProperty("items");

                    foreach (var item in detailItems.EnumerateArray())
                    {
                        var vidSnippet = item.GetProperty("snippet");
                        var vidStats = item.GetProperty("statistics");
                        var vidContent = item.GetProperty("contentDetails");

                        var video = new TrendingVideo
                        {
                            VideoId = item.GetProperty("id").GetString() ?? "",
                            Title = vidSnippet.GetProperty("title").GetString() ?? "",
                            ViewCount = long.Parse(vidStats.TryGetProperty("viewCount", out var vvc) ? vvc.GetString() ?? "0" : "0"),
                            LikeCount = long.Parse(vidStats.TryGetProperty("likeCount", out var vlc) ? vlc.GetString() ?? "0" : "0"),
                            CommentCount = long.Parse(vidStats.TryGetProperty("commentCount", out var vcc) ? vcc.GetString() ?? "0" : "0"),
                            Duration = ParseISO8601Duration(vidContent.GetProperty("duration").GetString() ?? ""),
                            UploadDate = vidSnippet.GetProperty("publishedAt").GetString() ?? "",
                            Platform = "YouTube"
                        };

                        video.Url = $"https://www.youtube.com/watch?v={video.VideoId}";

                        if (video.ViewCount > 0)
                        {
                            video.EngagementRate = (double)(video.LikeCount + video.CommentCount) / video.ViewCount * 100;
                        }

                        recentVideos.Add(video);
                    }
                }

                ProgressChanged?.Invoke(this, 70);

                // Tính metrics
                analysis = CalculateChannelMetrics(analysis, recentVideos);

                return analysis;
            }
            catch (Exception ex)
            {
                Log($"⚠️ YouTube API error: {ex.Message}");
                return null;
            }
        }

        private string ExtractYouTubeChannelId(string url)
        {
            // Handle: @username, /channel/ID, /c/name, /user/name
            var handleMatch = Regex.Match(url, @"youtube\.com/@([^/?]+)");
            if (handleMatch.Success) return "@" + handleMatch.Groups[1].Value;

            var channelMatch = Regex.Match(url, @"youtube\.com/channel/([^/?]+)");
            if (channelMatch.Success) return channelMatch.Groups[1].Value;

            var cMatch = Regex.Match(url, @"youtube\.com/c/([^/?]+)");
            if (cMatch.Success) return "@" + cMatch.Groups[1].Value;

            var userMatch = Regex.Match(url, @"youtube\.com/user/([^/?]+)");
            if (userMatch.Success) return "@" + userMatch.Groups[1].Value;

            return "";
        }

        #endregion

        #region TikTok Channel Analysis - Real Data

        /// <summary>
        /// Phân tích kênh TikTok với dữ liệu thật
        /// </summary>
        public async Task<ChannelAnalysis> AnalyzeTikTokChannelAsync(string channelUrl)
        {
            var analysis = new ChannelAnalysis { Platform = "TikTok" };

            try
            {
                Log($"🔍 Đang phân tích kênh TikTok: {channelUrl}");
                ProgressChanged?.Invoke(this, 10);

                var ytDlpPath = FindYtDlp();
                if (string.IsNullOrEmpty(ytDlpPath))
                {
                    Log("⚠️ Cần cài đặt yt-dlp");
                    return analysis;
                }

                // Lấy thông tin kênh và video
                var args = $"--dump-json --no-warnings --playlist-items 1-30 \"{channelUrl}\"";
                var result = await RunYtDlpWithRetryAsync(ytDlpPath, args);

                var recentVideos = new List<TrendingVideo>();
                var lines = result.Split('\n', StringSplitOptions.RemoveEmptyEntries);

                foreach (var line in lines)
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(line);
                        var root = doc.RootElement;

                        // Lấy thông tin kênh từ video đầu tiên
                        if (string.IsNullOrEmpty(analysis.ChannelName))
                        {
                            analysis.ChannelName = root.TryGetProperty("uploader", out var up) ? up.GetString() ?? "" :
                                                   root.TryGetProperty("creator", out var cr) ? cr.GetString() ?? "" : "";
                            analysis.ChannelId = root.TryGetProperty("uploader_id", out var uid) ? uid.GetString() ?? "" : "";
                            analysis.SubscriberCount = GetLongValue(root, "channel_follower_count");
                        }

                        var video = ParseTikTokVideo(root, "");
                        if (!string.IsNullOrEmpty(video.VideoId))
                        {
                            recentVideos.Add(video);
                        }
                    }
                    catch { }
                }

                ProgressChanged?.Invoke(this, 60);

                // Tính metrics
                if (recentVideos.Count > 0)
                {
                    analysis = CalculateTikTokChannelMetrics(analysis, recentVideos);
                }

                Log($"✅ Đã phân tích xong kênh TikTok: {analysis.ChannelName}");
                ProgressChanged?.Invoke(this, 100);
            }
            catch (Exception ex)
            {
                Log($"❌ Lỗi phân tích TikTok: {ex.Message}");
            }

            return analysis;
        }

        /// <summary>
        /// Tính metrics cho kênh TikTok
        /// </summary>
        private ChannelAnalysis CalculateTikTokChannelMetrics(ChannelAnalysis analysis, List<TrendingVideo> videos)
        {
            analysis.TotalVideos = videos.Count;
            analysis.TotalViews = videos.Sum(v => v.ViewCount);
            analysis.AverageViews = (long)videos.Average(v => v.ViewCount);
            analysis.MaxViews = videos.Max(v => v.ViewCount);
            analysis.MinViews = videos.Min(v => v.ViewCount);
            analysis.AverageDuration = (int)videos.Average(v => v.Duration);

            // TikTok engagement (likes + comments + shares + saves)
            var totalEngagement = videos.Sum(v => v.LikeCount + v.CommentCount + v.ShareCount + v.SaveCount);
            var totalViews = videos.Sum(v => v.ViewCount);
            analysis.EngagementRate = totalViews > 0 ? (double)totalEngagement / totalViews * 100 : 0;

            // Top videos
            analysis.TopPerformingVideos = videos
                .OrderByDescending(v => v.ViewCount)
                .Take(5)
                .ToList();

            // Optimal duration (TikTok: videos ngắn thường hiệu quả hơn)
            var topVideos = videos.OrderByDescending(v => v.ViewCount).Take(5).ToList();
            if (topVideos.Count > 0)
            {
                var minDur = topVideos.Min(v => v.Duration);
                var maxDur = topVideos.Max(v => v.Duration);
                analysis.OptimalDurationRange = $"{minDur}-{maxDur} giây";
            }

            // Upload frequency
            analysis.UploadFrequency = CalculateUploadFrequency(videos);

            // Title patterns
            analysis.CommonTitlePatterns = AnalyzeTitlePatterns(videos.Select(v => v.Title).ToList());

            // TikTok RPM estimate (lower than YouTube)
            analysis.EstimatedRPM = 0.02; // $0.02 per 1000 views (TikTok Creator Fund)
            analysis.EstimatedMonthlyRevenue = analysis.AverageViews * 30 * analysis.EstimatedRPM / 1000;

            // SEO Score
            analysis.SEOScore = CalculateSEOScore(videos);

            // Predicted growth (simple linear regression)
            analysis.PredictedGrowth = CalculatePredictedGrowth(videos);

            return analysis;
        }

        #endregion

        #region Channel Metrics Calculation

        /// <summary>
        /// Tính toán metrics cho kênh YouTube
        /// </summary>
        private ChannelAnalysis CalculateChannelMetrics(ChannelAnalysis analysis, List<TrendingVideo> videos)
        {
            if (videos.Count == 0) return analysis;

            analysis.TotalVideos = videos.Count;
            analysis.AverageViews = (long)videos.Average(v => v.ViewCount);
            analysis.MaxViews = videos.Max(v => v.ViewCount);
            analysis.MinViews = videos.Min(v => v.ViewCount);
            analysis.AverageDuration = (int)videos.Average(v => v.Duration);

            // Total engagement
            var totalLikes = videos.Sum(v => v.LikeCount);
            var totalComments = videos.Sum(v => v.CommentCount);
            var totalViews = videos.Sum(v => v.ViewCount);
            analysis.EngagementRate = totalViews > 0 ? (double)(totalLikes + totalComments) / totalViews * 100 : 0;

            // Top performing videos
            analysis.TopPerformingVideos = videos
                .OrderByDescending(v => v.ViewCount)
                .Take(5)
                .ToList();

            // Optimal duration range (from top videos)
            var topVideos = videos.OrderByDescending(v => v.ViewCount).Take(5).ToList();
            if (topVideos.Count > 0)
            {
                var minDur = topVideos.Min(v => v.Duration) / 60;
                var maxDur = topVideos.Max(v => v.Duration) / 60;
                analysis.OptimalDurationRange = $"{minDur}-{maxDur} phút";
            }

            // Upload frequency
            analysis.UploadFrequency = CalculateUploadFrequency(videos);

            // Title patterns analysis
            analysis.CommonTitlePatterns = AnalyzeTitlePatterns(videos.Select(v => v.Title).ToList());

            // vidIQ-like RPM estimation
            analysis.EstimatedRPM = CalculateEstimatedRPM(analysis);
            analysis.EstimatedMonthlyRevenue = analysis.AverageViews * 30 * analysis.EstimatedRPM / 1000;

            // View velocity (views per day)
            analysis.ViewVelocity = CalculateViewVelocity(videos);

            // SEO Score
            analysis.SEOScore = CalculateSEOScore(videos);

            // Predicted growth
            analysis.PredictedGrowth = CalculatePredictedGrowth(videos);

            // Topic clusters
            analysis.TopicClusters = ExtractTopicClusters(videos);

            return analysis;
        }

        private string CalculateUploadFrequency(List<TrendingVideo> videos)
        {
            if (videos.Count < 2) return "Không đủ dữ liệu";

            var dates = videos
                .Where(v => !string.IsNullOrEmpty(v.UploadDate))
                .Select(v =>
                {
                    if (DateTime.TryParse(v.UploadDate, out var date)) return date;
                    if (v.UploadDate.Length == 8 && DateTime.TryParseExact(v.UploadDate, "yyyyMMdd", null, DateTimeStyles.None, out var d)) return d;
                    return DateTime.MinValue;
                })
                .Where(d => d != DateTime.MinValue)
                .OrderByDescending(d => d)
                .Take(10)
                .ToList();

            if (dates.Count < 2) return "Không đủ dữ liệu";

            var daysDiff = (dates.First() - dates.Last()).TotalDays;
            var videosPerWeek = dates.Count / (daysDiff / 7);

            return videosPerWeek switch
            {
                >= 7 => $"Hàng ngày ({videosPerWeek:F1} video/tuần)",
                >= 3 => $"Thường xuyên ({videosPerWeek:F1} video/tuần)",
                >= 1 => $"Hàng tuần ({videosPerWeek:F1} video/tuần)",
                _ => $"Ít thường xuyên ({videosPerWeek:F1} video/tuần)"
            };
        }

        private double CalculateEstimatedRPM(ChannelAnalysis analysis)
        {
            // Base RPM estimate based on category and engagement
            double baseRPM = CategoryRPM.GetValueOrDefault("Default", 2.0);

            // Adjust by engagement rate
            if (analysis.EngagementRate > 5) baseRPM *= 1.3;
            else if (analysis.EngagementRate > 3) baseRPM *= 1.1;
            else if (analysis.EngagementRate < 1) baseRPM *= 0.7;

            // Adjust by subscriber count (larger channels get better rates)
            if (analysis.SubscriberCount > 1_000_000) baseRPM *= 1.5;
            else if (analysis.SubscriberCount > 100_000) baseRPM *= 1.2;
            else if (analysis.SubscriberCount < 10_000) baseRPM *= 0.8;

            return Math.Round(baseRPM, 2);
        }

        private double CalculateViewVelocity(List<TrendingVideo> videos)
        {
            // Views per day for recent videos
            var recentVideos = videos.Take(5).ToList();
            if (recentVideos.Count == 0) return 0;

            var totalViews = recentVideos.Sum(v => v.ViewCount);
            var avgDaysOld = recentVideos
                .Where(v => !string.IsNullOrEmpty(v.UploadDate))
                .Select(v =>
                {
                    if (DateTime.TryParse(v.UploadDate, out var date)) return (DateTime.Now - date).TotalDays;
                    return 30; // default
                })
                .DefaultIfEmpty(30)
                .Average();

            return avgDaysOld > 0 ? totalViews / avgDaysOld / recentVideos.Count : 0;
        }

        private double CalculateSEOScore(List<TrendingVideo> videos)
        {
            if (videos.Count == 0) return 0;

            double score = 50; // Base score

            // Title length (optimal: 50-70 chars)
            var avgTitleLength = videos.Average(v => v.Title.Length);
            if (avgTitleLength >= 50 && avgTitleLength <= 70) score += 15;
            else if (avgTitleLength >= 40 && avgTitleLength <= 80) score += 10;

            // Keywords in titles
            var keywordCount = videos.Sum(v =>
                Regex.Matches(v.Title, @"#\w+|" + @"\b(hướng dẫn|review|top|cách|bí quyết|tutorial|how to|best)\b",
                RegexOptions.IgnoreCase).Count);
            score += Math.Min(keywordCount * 2, 20);

            // Description presence
            var withDescription = videos.Count(v => !string.IsNullOrEmpty(v.Description) && v.Description.Length > 100);
            score += (withDescription / (double)videos.Count) * 15;

            return Math.Min(score, 100);
        }

        private double CalculatePredictedGrowth(List<TrendingVideo> videos)
        {
            if (videos.Count < 3) return 0;

            // Simple growth prediction based on view trend
            var orderedVideos = videos
                .Where(v => !string.IsNullOrEmpty(v.UploadDate))
                .OrderBy(v => v.UploadDate)
                .ToList();

            if (orderedVideos.Count < 3) return 0;

            var firstHalf = orderedVideos.Take(orderedVideos.Count / 2).Average(v => v.ViewCount);
            var secondHalf = orderedVideos.Skip(orderedVideos.Count / 2).Average(v => v.ViewCount);

            return firstHalf > 0 ? ((secondHalf - firstHalf) / firstHalf) * 100 : 0;
        }

        private List<string> ExtractTopicClusters(List<TrendingVideo> videos)
        {
            var allWords = videos
                .SelectMany(v => Regex.Split(v.Title.ToLower(), @"\W+"))
                .Where(w => w.Length > 3 && !IsStopWord(w))
                .GroupBy(w => w)
                .OrderByDescending(g => g.Count())
                .Take(10)
                .Select(g => g.Key)
                .ToList();

            return allWords;
        }

        #endregion

        #region Content Suggestions

        /// <summary>
        /// Đề xuất nội dung dựa trên phân tích xu hướng
        /// </summary>
        public async Task<ContentSuggestion> GenerateContentSuggestionsAsync(
            List<TrendingVideo> trendingVideos,
            ChannelAnalysis? channelAnalysis = null,
            string niche = "")
        {
            var suggestion = new ContentSuggestion();

            try
            {
                Log("🤖 Đang phân tích và tạo đề xuất nội dung...");
                ProgressChanged?.Invoke(this, 20);

                if (trendingVideos.Count > 0)
                {
                    // Trending topics extraction
                    suggestion.TrendingTopics = ExtractTrendingTopics(trendingVideos);

                    // Optimal video length
                    var avgDuration = trendingVideos.Average(v => v.Duration);
                    suggestion.OptimalLength = avgDuration switch
                    {
                        < 60 => "Shorts/Ngắn (< 1 phút)",
                        < 300 => "Ngắn (1-5 phút)",
                        < 600 => "Trung bình (5-10 phút)",
                        < 1200 => "Dài (10-20 phút)",
                        _ => "Rất dài (> 20 phút)"
                    };

                    // Best posting times
                    suggestion.BestPostingTimes = new List<string>
                    {
                        "📌 YouTube: 14:00-16:00, 19:00-21:00 (giờ địa phương)",
                        "📌 TikTok: 7:00-9:00, 12:00-15:00, 19:00-22:00"
                    };

                    // Title patterns
                    suggestion.TitlePatterns = GenerateTitlePatterns(trendingVideos);

                    // Content ideas
                    suggestion.ContentIdeas = GenerateContentIdeas(trendingVideos, niche);
                }

                ProgressChanged?.Invoke(this, 50);

                // SEO tips
                suggestion.SeoTips = GenerateSEOTips(trendingVideos);

                // Platform-specific tips
                suggestion.PlatformTips = GeneratePlatformTips(trendingVideos);

                // Monetization tips
                suggestion.MonetizationTips = GenerateMonetizationTips(channelAnalysis);

                // Posting frequency
                suggestion.PostingFrequency = CalculateOptimalPostingFrequency(trendingVideos);

                Log("✅ Đã tạo xong đề xuất nội dung");
                ProgressChanged?.Invoke(this, 100);
            }
            catch (Exception ex)
            {
                Log($"❌ Lỗi: {ex.Message}");
            }

            return suggestion;
        }

        private List<string> ExtractTrendingTopics(List<TrendingVideo> videos)
        {
            var topics = videos
                .SelectMany(v => Regex.Split(v.Title, @"\s+"))
                .Where(w => w.Length > 3 && !IsStopWord(w.ToLower()))
                .GroupBy(w => w.ToLower())
                .OrderByDescending(g => g.Count())
                .Take(15)
                .Select(g => g.Key)
                .ToList();

            return topics;
        }

        private List<string> GenerateTitlePatterns(List<TrendingVideo> videos)
        {
            var patterns = new List<string>();

            // Analyze patterns in top videos
            var topVideos = videos.OrderByDescending(v => v.ViewCount).Take(20).ToList();

            var hasNumber = topVideos.Count(v => Regex.IsMatch(v.Title, @"\d+"));
            var hasQuestion = topVideos.Count(v => v.Title.Contains("?"));
            var hasBrackets = topVideos.Count(v => v.Title.Contains("[") || v.Title.Contains("("));

            if (hasNumber > topVideos.Count * 0.3)
                patterns.Add($"🔢 Sử dụng số ({hasNumber * 100 / topVideos.Count}% top videos): 'Top 10...', '5 cách...'");

            if (hasQuestion > topVideos.Count * 0.2)
                patterns.Add($"❓ Đặt câu hỏi ({hasQuestion * 100 / topVideos.Count}%): 'Làm sao...?', 'Tại sao...?'");

            if (hasBrackets > topVideos.Count * 0.2)
                patterns.Add($"📎 Thêm context trong ngoặc ({hasBrackets * 100 / topVideos.Count}%): '[2024]', '(Full HD)'");

            patterns.Add("⚡ Tạo khẩn cấp: 'Ngay bây giờ', 'Không thể bỏ qua'");
            patterns.Add("🎯 Cụ thể hóa: 'Hướng dẫn chi tiết', 'Từ A-Z'");
            patterns.Add("😱 Gây tò mò: 'Bạn sẽ không tin...', 'Điều bất ngờ...'");

            return patterns;
        }

        private List<string> GenerateContentIdeas(List<TrendingVideo> trending, string niche)
        {
            var ideas = new List<string>();

            // Extract hot topics
            var hotTopics = trending
                .SelectMany(v => Regex.Split(v.Title, @"\s+"))
                .Where(w => w.Length > 4 && !IsStopWord(w.ToLower()))
                .GroupBy(w => w.ToLower())
                .OrderByDescending(g => g.Count())
                .Take(5)
                .Select(g => g.Key)
                .ToList();

            var templates = new[]
            {
                "🔥 Top 10 {0} hot nhất 2026",
                "📚 Hướng dẫn {0} cho người mới từ A-Z",
                "⚔️ So sánh {0} vs đối thủ - Cái nào tốt hơn?",
                "⚠️ 5 sai lầm khi {0} ai cũng mắc phải",
                "📝 Review trải nghiệm {0} sau 30 ngày sử dụng",
                "🚀 Cách {0} như chuyên gia trong 7 ngày",
                "🤫 {0} - Sự thật không ai nói cho bạn",
                "🎨 Biến hóa {0} theo phong cách riêng của bạn",
                "⏰ Thử thách {0} trong 24 giờ",
                "😲 Phản ứng khi xem {0} lần đầu tiên"
            };

            foreach (var topic in hotTopics.Take(3))
            {
                foreach (var template in templates.Take(4))
                {
                    ideas.Add(string.Format(template, topic));
                }
            }

            // Niche-specific ideas
            if (!string.IsNullOrEmpty(niche))
            {
                ideas.InsertRange(0, new[]
                {
                    $"🎯 === Ý tưởng cho niche '{niche}' ===",
                    $"📹 Day in my life: Một ngày làm {niche}",
                    $"🎬 Behind the scenes: Hậu trường {niche}",
                    $"❓ Q&A: Trả lời 10 câu hỏi về {niche}",
                    $"📊 {niche} năm 2026: Xu hướng và dự đoán"
                });
            }

            return ideas;
        }

        private List<string> GenerateSEOTips(List<TrendingVideo> videos)
        {
            var tips = new List<string>
            {
                "📌 Đặt keyword chính trong 60 ký tự đầu của title",
                "📝 Description tối thiểu 200 từ, keyword trong 2 câu đầu",
                "🏷️ Sử dụng 10-15 tags liên quan, tag đầu tiên là keyword chính",
                "🖼️ Thumbnail: Text lớn, màu tương phản, khuôn mặt người (nếu có)",
                "⏰ Đăng đúng khung giờ vàng của khán giả mục tiêu",
                "💬 Trả lời comment trong 1 giờ đầu để boost algorithm",
                "🔗 Thêm end screen trong 20s cuối video",
                "📺 Tạo playlist theo chủ đề để tăng watch time",
                "🔔 Nhắc người xem subscribe và bật chuông thông báo",
                "#️⃣ Sử dụng 3-5 hashtag trong description"
            };

            return tips;
        }

        private Dictionary<string, List<string>> GeneratePlatformTips(List<TrendingVideo> videos)
        {
            return new Dictionary<string, List<string>>
            {
                ["YouTube"] = new List<string>
                {
                    "✅ Video 8-15 phút tối ưu để chèn quảng cáo mid-roll",
                    "✅ CTR thumbnail > 5% là tốt, > 10% là xuất sắc",
                    "✅ Average View Duration > 50% để được recommend",
                    "✅ Hook mạnh trong 30 giây đầu để giữ người xem",
                    "✅ Upload consistency: Cố định lịch đăng video",
                    "✅ Tương tác community tab để tăng engagement"
                },
                ["TikTok"] = new List<string>
                {
                    "✅ Video 15-60 giây có tỷ lệ viral cao nhất",
                    "✅ Hook trong 1-3 giây đầu tiên rất quan trọng",
                    "✅ Trend sounds tăng reach 30-50%",
                    "✅ Đăng 3-5 video/ngày để maximize exposure",
                    "✅ Tham gia trend/challenge đang hot",
                    "✅ Sử dụng hashtag #fyp #viral #trending"
                }
            };
        }

        private List<string> GenerateMonetizationTips(ChannelAnalysis? analysis)
        {
            var tips = new List<string>
            {
                "💰 === Tips kiếm tiền ===",
                "📊 YouTube Partner: Cần 1,000 subs + 4,000 giờ watch time",
                "🎁 TikTok Creator Fund: Cần 10,000 followers + 100K views/tháng"
            };

            if (analysis != null)
            {
                tips.Add($"💵 Ước tính RPM của kênh: ${analysis.EstimatedRPM:F2}/1000 views");
                tips.Add($"📈 Doanh thu ước tính/tháng: ${analysis.EstimatedMonthlyRevenue:F0}");

                if (analysis.SubscriberCount > 10000)
                {
                    tips.Add("🤝 Kênh đủ điều kiện nhận sponsor (brand deals)");
                    tips.Add($"💼 Giá sponsor ước tính: ${analysis.SubscriberCount / 100}-{analysis.SubscriberCount / 50}/video");
                }
            }

            tips.AddRange(new[]
            {
                "🛒 Affiliate marketing: Thêm link sản phẩm trong description",
                "👕 Merchandise: Bán hàng hóa có thương hiệu riêng",
                "🎓 Khóa học online: Biến kiến thức thành sản phẩm",
                "☕ Super Chat/Donation: Livestream và nhận donate"
            });

            return tips;
        }

        private string CalculateOptimalPostingFrequency(List<TrendingVideo> videos)
        {
            // Analyze top performers
            var avgViews = videos.Average(v => v.ViewCount);

            return avgViews switch
            {
                > 1_000_000 => "1-2 video/tuần (chất lượng cao)",
                > 100_000 => "2-3 video/tuần (cân bằng)",
                > 10_000 => "3-5 video/tuần (tăng trưởng)",
                _ => "5-7 video/tuần (maximum exposure)"
            };
        }

        #endregion

        #region Title Analysis

        /// <summary>
        /// Phân tích patterns trong title
        /// </summary>
        private List<string> AnalyzeTitlePatterns(List<string> titles)
        {
            var patterns = new List<string>();

            // Word frequency analysis
            var wordFrequency = titles
                .SelectMany(t => Regex.Split(t.ToLower(), @"\W+"))
                .Where(w => w.Length > 3 && !IsStopWord(w))
                .GroupBy(w => w)
                .OrderByDescending(g => g.Count())
                .Take(10)
                .Select(g => $"{g.Key} ({g.Count()}x)");

            patterns.Add($"📊 Từ khóa phổ biến: {string.Join(", ", wordFrequency)}");

            // Pattern detection
            var numberCount = titles.Count(t => Regex.IsMatch(t, @"\d+"));
            var questionCount = titles.Count(t => t.Contains("?"));
            var exclamationCount = titles.Count(t => t.Contains("!"));
            var capsCount = titles.Count(t => t.Any(c => char.IsUpper(c)));

            if (numberCount > 0) patterns.Add($"🔢 {numberCount}/{titles.Count} titles có số");
            if (questionCount > 0) patterns.Add($"❓ {questionCount}/{titles.Count} titles là câu hỏi");
            if (exclamationCount > 0) patterns.Add($"❗ {exclamationCount}/{titles.Count} titles có dấu chấm than");

            // Average title length
            var avgLength = titles.Average(t => t.Length);
            patterns.Add($"📏 Độ dài title trung bình: {avgLength:F0} ký tự");

            return patterns;
        }

        #endregion

        #region Hashtag Suggestions

        /// <summary>
        /// Đề xuất hashtag dựa trên nội dung và platform
        /// </summary>
        public List<string> SuggestHashtags(string platform, string content, string country = "US")
        {
            var hashtags = new List<string>();

            // Platform base hashtags
            if (platform.ToLower() == "tiktok")
            {
                hashtags.AddRange(new[] { "#fyp", "#foryou", "#viral", "#trending", "#foryoupage" });
            }
            else if (platform.ToLower() == "youtube")
            {
                hashtags.AddRange(new[] { "#shorts", "#youtube", "#viral" });
            }

            // Country-specific
            var countryTags = country.ToUpper() switch
            {
                "VN" => new[] { "#vietnam", "#việtnam", "#xuhuong" },
                "JP" => new[] { "#japan", "#日本", "#おすすめ" },
                "KR" => new[] { "#korea", "#한국", "#추천" },
                "US" => new[] { "#usa", "#american" },
                _ => Array.Empty<string>()
            };
            hashtags.AddRange(countryTags);

            // Content-based
            var contentWords = Regex.Split(content.ToLower(), @"\W+")
                .Where(w => w.Length > 4 && !IsStopWord(w))
                .Take(5)
                .Select(w => "#" + w);
            hashtags.AddRange(contentWords);

            return hashtags.Distinct().Take(20).ToList();
        }

        #endregion

        #region Helpers

        private TrendingVideo ParseYtDlpVideo(JsonElement root, string countryCode)
        {
            return new TrendingVideo
            {
                VideoId = GetStringValue(root, "id"),
                Title = GetStringValue(root, "title"),
                Channel = GetStringValue(root, "channel", GetStringValue(root, "uploader")),
                ChannelId = GetStringValue(root, "channel_id"),
                ViewCount = GetLongValue(root, "view_count"),
                LikeCount = GetLongValue(root, "like_count"),
                CommentCount = GetLongValue(root, "comment_count"),
                Duration = GetIntValue(root, "duration"),
                UploadDate = GetStringValue(root, "upload_date"),
                Thumbnail = GetStringValue(root, "thumbnail"),
                Description = GetStringValue(root, "description"),
                Url = GetStringValue(root, "webpage_url", GetStringValue(root, "url")),
                Platform = "YouTube",
                Country = countryCode
            };
        }

        private string GetStringValue(JsonElement root, string propertyName, string defaultValue = "")
        {
            try
            {
                if (root.TryGetProperty(propertyName, out var prop))
                {
                    if (prop.ValueKind == JsonValueKind.String)
                        return prop.GetString() ?? defaultValue;
                    if (prop.ValueKind == JsonValueKind.Null)
                        return defaultValue;
                    return prop.ToString() ?? defaultValue;
                }
            }
            catch { }
            return defaultValue;
        }

        private long GetLongValue(JsonElement root, string propertyName, long defaultValue = 0)
        {
            try
            {
                if (root.TryGetProperty(propertyName, out var prop))
                {
                    if (prop.ValueKind == JsonValueKind.Number)
                        return prop.GetInt64();
                    if (prop.ValueKind == JsonValueKind.String && long.TryParse(prop.GetString(), out var val))
                        return val;
                }
            }
            catch { }
            return defaultValue;
        }

        private int GetIntValue(JsonElement root, string propertyName, int defaultValue = 0)
        {
            try
            {
                if (root.TryGetProperty(propertyName, out var prop))
                {
                    if (prop.ValueKind == JsonValueKind.Number)
                    {
                        // Handle float duration like 1202.0
                        if (prop.TryGetInt32(out var intVal))
                            return intVal;
                        if (prop.TryGetDouble(out var doubleVal))
                            return (int)doubleVal;
                    }
                    if (prop.ValueKind == JsonValueKind.String && int.TryParse(prop.GetString(), out var val))
                        return val;
                }
            }
            catch { }
            return defaultValue;
        }

        private int ParseISO8601Duration(string duration)
        {
            // Parse PT#H#M#S format
            var match = Regex.Match(duration, @"PT(?:(\d+)H)?(?:(\d+)M)?(?:(\d+)S)?");
            if (!match.Success) return 0;

            var hours = match.Groups[1].Success ? int.Parse(match.Groups[1].Value) : 0;
            var minutes = match.Groups[2].Success ? int.Parse(match.Groups[2].Value) : 0;
            var seconds = match.Groups[3].Success ? int.Parse(match.Groups[3].Value) : 0;

            return hours * 3600 + minutes * 60 + seconds;
        }

        private bool IsStopWord(string word)
        {
            var stopWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                // English
                "the", "and", "for", "with", "this", "that", "from", "have", "will", "been",
                "what", "when", "where", "which", "while", "your", "about", "into", "more",
                "video", "official", "music", "full", "part", "episode", "new", "best",
                // Vietnamese
                "của", "và", "cho", "với", "này", "đó", "từ", "được", "sẽ", "trong",
                "những", "các", "một", "là", "có", "không", "như", "để", "theo", "đến",
                "trên", "cùng", "cũng", "rất", "nhiều", "hay", "tại", "khi"
            };
            return stopWords.Contains(word);
        }

        private string FindYtDlp()
        {
            if (OperatingSystem.IsMacOS())
                return Util.ToolsManager.YtDlpPath;

            // Danh sách đường dẫn cần kiểm tra
            var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            
            var paths = new[]
            {
                // Thư mục hiện tại
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "yt-dlp.exe"),
                "yt-dlp.exe",
                // WinGet installation paths
                Path.Combine(localAppData, @"Microsoft\WinGet\Links\yt-dlp.exe"),
                Path.Combine(localAppData, @"Microsoft\WinGet\Packages\yt-dlp.yt-dlp_Microsoft.Winget.Source_8wekyb3d8bbwe\yt-dlp.exe"),
                // Common locations
                Path.Combine(_basePath, "yt-dlp.exe"),
                Path.Combine(_basePath, "tools", "yt-dlp.exe"),
                @"C:\Tools\yt-dlp.exe",
                Path.Combine(userProfile, @"scoop\shims\yt-dlp.exe"),
                @"C:\ProgramData\chocolatey\bin\yt-dlp.exe"
            };

            foreach (var path in paths)
            {
                Log($"🔍 Kiểm tra: {path}");
                if (File.Exists(path))
                {
                    Log($"✅ Tìm thấy yt-dlp: {path}");
                    return path;
                }
            }

            // Check PATH using where.exe
            try
            {
                Log("🔍 Đang tìm yt-dlp trong PATH...");
                var process = Process.Start(new ProcessStartInfo
                {
                    FileName = "where.exe",
                    Arguments = "yt-dlp",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                });

                if (process != null)
                {
                    var output = process.StandardOutput.ReadToEnd().Trim();
                    process.WaitForExit(5000);
                    var firstLine = output.Split('\n')[0].Trim();
                    if (!string.IsNullOrEmpty(firstLine) && File.Exists(firstLine))
                    {
                        Log($"✅ Tìm thấy yt-dlp trong PATH: {firstLine}");
                        return firstLine;
                    }
                }
            }
            catch (Exception ex)
            {
                Log($"⚠️ Lỗi tìm yt-dlp: {ex.Message}");
            }

            Log("❌ Không tìm thấy yt-dlp! Cài đặt: winget install yt-dlp");
            return "";
        }

        private async Task<string> RunYtDlpWithRetryAsync(string ytDlpPath, string args)
        {
            return await RetryAsync(async () =>
            {
                return await RunYtDlpAsync(ytDlpPath, args, ProcessTimeoutSeconds);
            });
        }

        private async Task<string> RunYtDlpAsync(string ytDlpPath, string args, int timeoutSeconds)
        {
            var output = new StringBuilder();
            var error = new StringBuilder();

            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = ytDlpPath,
                    Arguments = args,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                }
            };

            process.OutputDataReceived += (s, e) => { if (e.Data != null) output.AppendLine(e.Data); };
            process.ErrorDataReceived += (s, e) => { if (e.Data != null) error.AppendLine(e.Data); };

            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
            try
            {
                await process.WaitForExitAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(); } catch { }
                throw new TimeoutException($"yt-dlp timed out after {timeoutSeconds}s");
            }

            return output.ToString();
        }

        private async Task<T> RetryAsync<T>(Func<Task<T>> action)
        {
            Exception? lastException = null;

            for (int i = 0; i < MaxRetries; i++)
            {
                try
                {
                    return await action();
                }
                catch (Exception ex)
                {
                    lastException = ex;
                    Log($"⚠️ Retry {i + 1}/{MaxRetries}: {ex.Message}");

                    if (i < MaxRetries - 1)
                    {
                        await Task.Delay(RetryDelayMs * (int)Math.Pow(2, i)); // Exponential backoff
                    }
                }
            }

            throw lastException ?? new Exception("All retries failed");
        }

        private void Log(string message)
        {
            LogMessage?.Invoke(this, message);
        }

        #endregion
    }

    #region Data Models

    public class TrendingVideo
    {
        public string VideoId { get; set; } = "";
        public string Title { get; set; } = "";
        public string Channel { get; set; } = "";
        public string ChannelId { get; set; } = "";
        public string Url { get; set; } = "";
        public string Thumbnail { get; set; } = "";
        public string Description { get; set; } = "";
        public long ViewCount { get; set; }
        public long LikeCount { get; set; }
        public long CommentCount { get; set; }
        public long ShareCount { get; set; }
        public long SaveCount { get; set; }
        public int Duration { get; set; }
        public string UploadDate { get; set; } = "";
        public string Platform { get; set; } = "";
        public string Country { get; set; } = "";
        public double EngagementRate { get; set; }

        public string ViewCountFormatted => FormatNumber(ViewCount);
        public string LikeCountFormatted => FormatNumber(LikeCount);
        public string DurationFormatted => Duration < 60
            ? $"{Duration}s"
            : Duration < 3600
                ? TimeSpan.FromSeconds(Duration).ToString(@"m\:ss")
                : TimeSpan.FromSeconds(Duration).ToString(@"h\:mm\:ss");

        private static string FormatNumber(long num)
        {
            if (num >= 1_000_000_000) return $"{num / 1_000_000_000.0:F1}B";
            if (num >= 1_000_000) return $"{num / 1_000_000.0:F1}M";
            if (num >= 1_000) return $"{num / 1_000.0:F1}K";
            return num.ToString("N0");
        }
    }

    public class ChannelAnalysis
    {
        public string Platform { get; set; } = "";
        public string ChannelName { get; set; } = "";
        public string ChannelId { get; set; } = "";

        // Basic metrics
        public long SubscriberCount { get; set; }
        public int TotalVideos { get; set; }
        public long TotalViews { get; set; }

        // Video metrics
        public long AverageViews { get; set; }
        public long MaxViews { get; set; }
        public long MinViews { get; set; }
        public int AverageDuration { get; set; }
        public string OptimalDurationRange { get; set; } = "";

        // Engagement
        public double EngagementRate { get; set; }

        // Upload patterns
        public string UploadFrequency { get; set; } = "";

        // Top content
        public List<TrendingVideo> TopPerformingVideos { get; set; } = new();
        public List<string> CommonTitlePatterns { get; set; } = new();

        // vidIQ-like metrics
        public double EstimatedRPM { get; set; }
        public double EstimatedMonthlyRevenue { get; set; }
        public double ViewVelocity { get; set; }
        public double SEOScore { get; set; }
        public double PredictedGrowth { get; set; }

        // ML-extracted
        public List<string> TopicClusters { get; set; } = new();

        // Formatted
        public string SubscriberCountFormatted => FormatNumber(SubscriberCount);
        public string AverageViewsFormatted => FormatNumber(AverageViews);
        public string MaxViewsFormatted => FormatNumber(MaxViews);
        public string EngagementRateFormatted => $"{EngagementRate:F2}%";
        public string EstimatedRevenueFormatted => $"${EstimatedMonthlyRevenue:F0}/tháng";

        private static string FormatNumber(long num)
        {
            if (num >= 1_000_000_000) return $"{num / 1_000_000_000.0:F1}B";
            if (num >= 1_000_000) return $"{num / 1_000_000.0:F1}M";
            if (num >= 1_000) return $"{num / 1_000.0:F1}K";
            return num.ToString("N0");
        }
    }

    public class ContentSuggestion
    {
        public List<string> TrendingTopics { get; set; } = new();
        public List<string> ContentIdeas { get; set; } = new();
        public List<string> TitlePatterns { get; set; } = new();
        public List<string> SeoTips { get; set; } = new();
        public List<string> MonetizationTips { get; set; } = new();
        public List<string> BestPostingTimes { get; set; } = new();
        public string OptimalLength { get; set; } = "";
        public string PostingFrequency { get; set; } = "";
        public Dictionary<string, List<string>> PlatformTips { get; set; } = new();
    }

    #endregion
}
