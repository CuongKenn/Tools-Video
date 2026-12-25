using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using KennDev.VideoTools.Util;

namespace KennDev.VideoTools.Services
{
    /// <summary>
    /// 🎯 Content Hunter - Module Săn Mồi Video Tự Động
    /// Sử dụng yt-dlp để BYPASS bảo mật của Bilibili, Douyin, TikTok
    /// Crawl video viral mà KHÔNG cần API key
    /// TỰ ĐỘNG DỊCH từ khóa sang tiếng Trung khi search Bilibili/Douyin
    /// Sử dụng Playwright để scrape TikTok search (bypass yt-dlp limitation)
    /// </summary>
    public class ContentHunterService : IAsyncDisposable
    {
        private readonly HttpClient _httpClient;
        private readonly string _basePath;
        private TikTokScraperService? _tikTokScraper; // Playwright-based scraper
        private DouyinScraperService? _douyinScraper; // Playwright-based scraper for Douyin

        public event EventHandler<string>? LogMessage;
        public event EventHandler<double>? ProgressChanged;

        public async ValueTask DisposeAsync()
        {
            _httpClient.Dispose();
            _ytDlpCheckLock.Dispose();
            var shutdown = Task.WhenAll(
                _tikTokScraper?.DisposeAsync().AsTask() ?? Task.CompletedTask,
                _douyinScraper?.DisposeAsync().AsTask() ?? Task.CompletedTask);
            try
            {
                await shutdown.WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch (TimeoutException)
            {
                LogMessage?.Invoke(this, "Quá thời gian chờ đóng trình duyệt.");
            }
        }

        // User-Agents để giả lập trình duyệt
        private static readonly string[] UserAgents = new[]
        {
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36",
            "Mozilla/5.0 (iPhone; CPU iPhone OS 16_6 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/16.6 Mobile/15E148 Safari/604.1",
            "Mozilla/5.0 (Linux; Android 13; SM-S918B) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Mobile Safari/537.36"
        };

        public ContentHunterService(string basePath)
        {
            _basePath = basePath;

            var handler = new HttpClientHandler
            {
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                AllowAutoRedirect = true
            };

            _httpClient = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(60) // Tăng timeout cho việc tải file
            };

            // Default headers
            _httpClient.DefaultRequestHeaders.Add("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,image/webp,*/*;q=0.8");
            _httpClient.DefaultRequestHeaders.Add("Accept-Language", "zh-CN,zh;q=0.9,en;q=0.8,vi;q=0.7");
            _httpClient.DefaultRequestHeaders.Add("Cache-Control", "no-cache");
        }

        #region 🔍 YT-DLP SEARCH - BYPASS TẤT CẢ BẢO MẬT

        private bool? _ytDlpAvailable = null;
        private readonly SemaphoreSlim _ytDlpCheckLock = new(1, 1);

        /// <summary>
        /// Kiểm tra yt-dlp có sẵn không, nếu không thì tự động tải từ GitHub
        /// </summary>
        private async Task<bool> IsYtDlpAvailableAsync()
        {
            if (_ytDlpAvailable.HasValue) return _ytDlpAvailable.Value;

            await _ytDlpCheckLock.WaitAsync();
            try
            {
                if (_ytDlpAvailable.HasValue) return _ytDlpAvailable.Value;

                // Kiểm tra file yt-dlp.exe có tồn tại không
                if (!File.Exists(ToolsManager.YtDlpPath))
                {
                    // Thử tìm trong PATH
                    var inPath = await CheckYtDlpInPathAsync();
                    if (inPath)
                    {
                        // Dùng từ PATH - ToolsManager sẽ handle
                        _ytDlpAvailable = true;
                        return true;
                    }

                    // Không tìm thấy, tải từ GitHub
                    LogMessage?.Invoke(this, "📥 Đang cài đặt công cụ hỗ trợ...");
                    var downloaded = await DownloadYtDlpAsync();
                    if (!downloaded)
                    {
                        _ytDlpAvailable = false;
                        return false;
                    }
                }

                // Kiểm tra version
                var psi = new ProcessStartInfo
                {
                    FileName = ToolsManager.YtDlpPath,
                    Arguments = "--version",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };

                using var process = new Process { StartInfo = psi };
                process.Start();
                var completed = await Task.Run(() => process.WaitForExit(10000));
                
                _ytDlpAvailable = completed && process.ExitCode == 0;
                
                if (_ytDlpAvailable.Value)
                {
                    var version = await process.StandardOutput.ReadToEndAsync();
                    LogMessage?.Invoke(this, "✓ Công cụ hỗ trợ đã sẵn sàng");
                }
                else
                {
                    LogMessage?.Invoke(this, "❌ Không thể khởi động công cụ hỗ trợ");
                }

                return _ytDlpAvailable.Value;
            }
            finally
            {
                _ytDlpCheckLock.Release();
            }
        }

        /// <summary>
        /// Kiểm tra yt-dlp có trong PATH không
        /// </summary>
        private async Task<bool> CheckYtDlpInPathAsync()
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "yt-dlp",
                    Arguments = "--version",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };

                using var process = new Process { StartInfo = psi };
                process.Start();
                var completed = await Task.Run(() => process.WaitForExit(5000));
                
                if (completed && process.ExitCode == 0)
                {
                    var version = await process.StandardOutput.ReadToEndAsync();
                    // Log removed - không hiện chi tiết kỹ thuật
                    return true;
                }
            }
            catch { }
            
            return false;
        }

        /// <summary>
        /// Tải yt-dlp từ GitHub releases
        /// </summary>
        private async Task<bool> DownloadYtDlpAsync()
        {
            try
            {
                LogMessage?.Invoke(this, "🌐 Đang tải công cụ hỗ trợ...");
                
                using var downloadClient = new HttpClient();
                downloadClient.Timeout = TimeSpan.FromMinutes(5);
                downloadClient.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0");

                var response = await downloadClient.GetAsync("https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp.exe", HttpCompletionOption.ResponseHeadersRead);
                response.EnsureSuccessStatusCode();

                var totalBytes = response.Content.Headers.ContentLength ?? 0;
                // Size log removed - không hiện chi tiết kỹ thuật

                // Tạo thư mục nếu chưa có
                var dir = Path.GetDirectoryName(ToolsManager.YtDlpPath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                // Tải và ghi file
                using var contentStream = await response.Content.ReadAsStreamAsync();
                using var fileStream = new FileStream(ToolsManager.YtDlpPath, FileMode.Create, FileAccess.Write, FileShare.None, 8192, true);
                
                var buffer = new byte[8192];
                long totalRead = 0;
                int bytesRead;
                var lastProgress = 0;

                while ((bytesRead = await contentStream.ReadAsync(buffer, 0, buffer.Length)) > 0)
                {
                    await fileStream.WriteAsync(buffer, 0, bytesRead);
                    totalRead += bytesRead;

                    if (totalBytes > 0)
                    {
                        var progress = (int)(totalRead * 100 / totalBytes);
                        if (progress >= lastProgress + 10)
                        {
                            lastProgress = progress;
                            LogMessage?.Invoke(this, $"⏳ Đang cài đặt: {progress}%");
                            ProgressChanged?.Invoke(this, progress);
                        }
                    }
                }

                LogMessage?.Invoke(this, "✅ Cài đặt hoàn tất!");
                return true;
            }
            catch (Exception ex)
            {
                LogMessage?.Invoke(this, $"❌ Lỗi cài đặt: {ex.Message}");
                LogMessage?.Invoke(this, "💡 Vui lòng kiểm tra kết nối mạng và thử lại");
                return false;
            }
        }

        /// <summary>
        /// 🎯 MASTER SEARCH - Sử dụng yt-dlp để search Bilibili (vượt bảo mật)
        /// TỰ ĐỘNG DỊCH sang tiếng Trung nếu keyword không phải tiếng Trung
        /// </summary>
        public async Task<List<HuntedVideo>> HuntBilibiliAsync(string keyword, HuntOptions? options = null)
        {
            options ??= new HuntOptions();
            var videos = new List<HuntedVideo>();

            // 🔄 TỰ ĐỘNG DỊCH sang tiếng Trung nếu cần
            var searchKeyword = keyword;
            if (!IsChineseText(keyword))
            {
                LogMessage?.Invoke(this, $"[Bilibili] 🌐 Phát hiện keyword không phải tiếng Trung, đang dịch...");
                searchKeyword = await TranslateToChineseAsync(keyword);
                LogMessage?.Invoke(this, $"[Bilibili] 🌐 Đã dịch: \"{keyword}\" → \"{searchKeyword}\"");
            }

            LogMessage?.Invoke(this, $"[Bilibili] 🔍 Đang săn video: \"{searchKeyword}\"...");

            // Thử yt-dlp trước, nếu không được thì dùng API
            try
            {
                // Kiểm tra yt-dlp có sẵn không
                if (await IsYtDlpAvailableAsync())
                {
                    LogMessage?.Invoke(this, $"[Bilibili] ⚡ Đang tìm kiếm với kết quả tối ưu...");
                    
                    // Sử dụng yt-dlp với bilisearch
                    var searchQuery = $"bilisearch:{searchKeyword}";
                    var result = await RunYtDlpSearchAsync(searchQuery, "Bilibili", options.MaxResults * 2);

                    // Nếu yt-dlp trả về kết quả
                    if (result.Count > 0)
                    {
                        foreach (var video in result)
                        {
                            if (video.ViewCount >= options.MinViews)
                            {
                                video.ViralScore = CalculateViralScore(video);
                                videos.Add(video);
                            }
                        }

                        LogMessage?.Invoke(this, $"[Bilibili] ✓ Tìm thấy {videos.Count} video (>= {options.MinViews:N0} views)");
                        
                        if (videos.Count > 0)
                        {
                            return videos.OrderByDescending(v => v.ViralScore).Take(options.MaxResults).ToList();
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                LogMessage?.Invoke(this, $"[Bilibili] ⚠️ Không tìm được: {ex.Message}");
            }

            // Fallback to API (luôn thử API nếu yt-dlp không trả về kết quả)
            LogMessage?.Invoke(this, $"[Bilibili] 🔄 Sử dụng Bilibili API...");
            videos = await HuntBilibiliApiAsync(searchKeyword, options);

            return videos.OrderByDescending(v => v.ViralScore).Take(options.MaxResults).ToList();
        }

        /// <summary>
        /// 🎯 DOUYIN HUNTER - Bypass bảo mật Douyin (TikTok Trung Quốc)
        /// TỰ ĐỘNG DỊCH sang tiếng Trung nếu keyword không phải tiếng Trung
        /// </summary>
        public async Task<List<HuntedVideo>> HuntDouyinAsync(string keyword, HuntOptions? options = null)
        {
            options ??= new HuntOptions();
            var videos = new List<HuntedVideo>();

            LogMessage?.Invoke(this, $"[Douyin] 🔍 Đang săn video cho keyword: \"{keyword}\"...");

            // Sử dụng Playwright scraper - Douyin KHÔNG cần VPN
            try
            {
                LogMessage?.Invoke(this, "[Douyin] ⚡ Đang tìm kiếm video...");
                
                _douyinScraper ??= new DouyinScraperService();
                _douyinScraper.LogMessage += (s, msg) => LogMessage?.Invoke(this, msg);

                var douyinVideos = await _douyinScraper.SearchVideosAsync(keyword, options.MaxResults);

                foreach (var douyinVideo in douyinVideos)
                {
                    if (options.MinViews > 0 && douyinVideo.ViewCount < options.MinViews) continue;

                    var video = new HuntedVideo
                    {
                        Platform = "Douyin",
                        VideoId = douyinVideo.VideoId,
                        Title = douyinVideo.Title,
                        Author = douyinVideo.Author,
                        ViewCount = douyinVideo.ViewCount,
                        LikeCount = douyinVideo.LikeCount,
                        Duration = douyinVideo.Duration,
                        ThumbnailUrl = douyinVideo.ThumbnailUrl,
                        VideoUrl = douyinVideo.VideoUrl
                    };
                    video.ViralScore = CalculateViralScore(video);
                    videos.Add(video);
                }

                if (videos.Count > 0)
                {
                    LogMessage?.Invoke(this, $"[Douyin] ✓ Tìm thấy {videos.Count} video!");
                    return videos.OrderByDescending(v => v.ViralScore).Take(options.MaxResults).ToList();
                }
            }
            catch (Exception ex)
            {
                LogMessage?.Invoke(this, $"[Douyin] ⚠️ Lỗi: {ex.Message}");
            }

            // Fallback message
            if (videos.Count == 0)
            {
                LogMessage?.Invoke(this, "[Douyin] ℹ️ Không tìm được video. Có thể do:");
                LogMessage?.Invoke(this, "[Douyin]    1. Douyin có CAPTCHA cần xác minh");
                LogMessage?.Invoke(this, "[Douyin]    2. Trình duyệt chưa được cài đặt");
                LogMessage?.Invoke(this, "[Douyin] 💡 Vui lòng cài đặt lại hoặc thử keyword khác");
            }

            return videos;
        }

        /// <summary>
        /// 🎯 TIKTOK HUNTER - Dùng popular users vì yt-dlp không hỗ trợ search
        /// Lưu ý: tiktok:tag và tiktok:search đều BROKEN
        /// </summary>
        public async Task<List<HuntedVideo>> HuntTikTokAsync(string keyword, HuntOptions? options = null)
        {
            options ??= new HuntOptions();
            var videos = new List<HuntedVideo>();

            LogMessage?.Invoke(this, $"[TikTok] 🔍 Đang săn video cho keyword: \"{keyword}\"...");

            // Phương pháp 1: Sử dụng Playwright scraper (ưu tiên)
            try
            {
                LogMessage?.Invoke(this, "[TikTok] ⚡ Đang tìm kiếm video...");
                
                _tikTokScraper ??= new TikTokScraperService();
                _tikTokScraper.LogMessage += (s, msg) => LogMessage?.Invoke(this, msg);

                var tikTokVideos = await _tikTokScraper.SearchVideosAsync(keyword, options.MaxResults);

                foreach (var tikTokVideo in tikTokVideos)
                {
                    if (options.MinViews > 0 && tikTokVideo.ViewCount < options.MinViews) continue;

                    var video = new HuntedVideo
                    {
                        Platform = "TikTok",
                        VideoId = tikTokVideo.VideoId,
                        Title = tikTokVideo.Title,
                        Author = tikTokVideo.Author,
                        ViewCount = tikTokVideo.ViewCount,
                        LikeCount = tikTokVideo.LikeCount,
                        Duration = tikTokVideo.Duration,
                        ThumbnailUrl = tikTokVideo.ThumbnailUrl,
                        VideoUrl = tikTokVideo.VideoUrl
                    };
                    video.ViralScore = CalculateViralScore(video);
                    videos.Add(video);
                }

                if (videos.Count > 0)
                {
                    LogMessage?.Invoke(this, $"[TikTok] ✓ Tìm thấy {videos.Count} video!");
                    return videos.OrderByDescending(v => v.ViralScore).Take(options.MaxResults).ToList();
                }
            }
            catch (Exception ex)
            {
                LogMessage?.Invoke(this, $"[TikTok] ⚠️ Lỗi: {ex.Message}");
                LogMessage?.Invoke(this, "[TikTok] 🔄 Đang thử phương pháp khác...");
            }

            // Phương pháp 2: Fallback - Lấy từ các TikTok users phổ biến
            if (!await IsYtDlpAvailableAsync())
            {
                LogMessage?.Invoke(this, "[TikTok] ⚠️ Công cụ hỗ trợ không có sẵn");
                return videos;
            }

            try
            {
                LogMessage?.Invoke(this, "[TikTok] ℹ️ Fallback: Lấy video từ các user phổ biến...");
                var popularUsers = GetTikTokPopularUsers(keyword);
                
                foreach (var userUrl in popularUsers)
                {
                    try
                    {
                        LogMessage?.Invoke(this, $"[TikTok] 🔄 Crawl: {userUrl}...");
                        var result = await RunYtDlpExtractAsync(userUrl, "TikTok", Math.Max(5, options.MaxResults / popularUsers.Count));
                        
                        foreach (var video in result)
                        {
                            var matchesKeyword = string.IsNullOrEmpty(keyword) || 
                                (video.Title?.ToLower().Contains(keyword.ToLower()) == true) ||
                                (video.Description?.ToLower().Contains(keyword.ToLower()) == true);
                            
                            if (matchesKeyword && (options.MinViews == 0 || video.ViewCount >= options.MinViews))
                            {
                                video.ViralScore = CalculateViralScore(video);
                                if (!videos.Any(v => v.VideoId == video.VideoId))
                                {
                                    videos.Add(video);
                                }
                            }
                        }

                        if (videos.Count >= options.MaxResults) break;
                    }
                    catch (Exception ex)
                    {
                        LogMessage?.Invoke(this, $"[TikTok] ⚠️ Lỗi crawl {userUrl}: {ex.Message}");
                    }
                }

                LogMessage?.Invoke(this, $"[TikTok] ✓ Fallback tìm thấy {videos.Count} video");
            }
            catch (Exception ex)
            {
                LogMessage?.Invoke(this, $"[TikTok] ❌ Lỗi: {ex.Message}");
            }

            return videos.OrderByDescending(v => v.ViralScore).Take(options.MaxResults).ToList();
        }

        /// <summary>
        /// Lấy danh sách TikTok users phổ biến theo category/keyword
        /// </summary>
        private List<string> GetTikTokPopularUsers(string keyword)
        {
            // Danh sách các TikTok users phổ biến theo category
            var categoryUsers = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase)
            {
                ["funny"] = new() { "@tiktok", "@khaby.lame", "@bellapoarch", "@charlidamelio" },
                ["dance"] = new() { "@charlidamelio", "@addisonre", "@bellapoarch", "@willsmith" },
                ["food"] = new() { "@gordonramsayofficial", "@salt_bae", "@foodie" },
                ["music"] = new() { "@tiktok", "@bellapoarch", "@dojacat", "@lizzo" },
                ["comedy"] = new() { "@khaby.lame", "@comedycentral", "@snoopdogg" },
                ["game"] = new() { "@ninja", "@pewdiepie", "@mrbeast" },
                ["beauty"] = new() { "@jamescharles", "@charlidamelio", "@addisonre" },
                ["travel"] = new() { "@tiktok", "@natgeo", "@explorepage" },
                ["fitness"] = new() { "@willsmith", "@therock", "@gymshark" },
                ["pet"] = new() { "@tiktok", "@dogs", "@cats" },
                ["default"] = new() { "@tiktok", "@khaby.lame", "@charlidamelio", "@bellapoarch", "@mrbeast" },
            };

            // Tìm category phù hợp
            foreach (var category in categoryUsers.Keys)
            {
                if (keyword.ToLower().Contains(category))
                {
                    return categoryUsers[category].Select(u => $"https://www.tiktok.com/{u}").ToList();
                }
            }

            // Mặc định
            return categoryUsers["default"].Select(u => $"https://www.tiktok.com/{u}").ToList();
        }

        /// <summary>
        /// 🎯 YOUTUBE SHORTS HUNTER
        /// </summary>
        public async Task<List<HuntedVideo>> HuntYouTubeShortsAsync(string keyword, HuntOptions? options = null)
        {
            options ??= new HuntOptions();
            var videos = new List<HuntedVideo>();

            LogMessage?.Invoke(this, $"[YouTube] 🔍 Đang săn Shorts: \"{keyword}\"...");

            try
            {
                if (!await IsYtDlpAvailableAsync())
                {
                    LogMessage?.Invoke(this, $"[YouTube] ⚠️ Công cụ hỗ trợ không có sẵn");
                    return videos;
                }

                // YouTube search với filter shorts - format đúng: ytsearch{number}:keyword
                var searchQuery = $"ytsearch{options.MaxResults * 2}:{keyword} #shorts";
                var result = await RunYtDlpSearchAsync(searchQuery, "YouTube", options.MaxResults * 2);

                foreach (var video in result)
                {
                    // Chỉ lấy video ngắn (< 180s cho Shorts)
                    if (video.Duration.TotalSeconds <= 180 && video.ViewCount >= options.MinViews)
                    {
                        video.ViralScore = CalculateViralScore(video);
                        videos.Add(video);
                    }
                }

                LogMessage?.Invoke(this, $"[YouTube] ✓ Tìm thấy {videos.Count} Shorts");
            }
            catch (Exception ex)
            {
                LogMessage?.Invoke(this, $"[YouTube] ❌ Lỗi: {ex.Message}");
            }

            return videos.OrderByDescending(v => v.ViralScore).Take(options.MaxResults).ToList();
        }

        /// <summary>
        /// 🚀 MASTER FUNCTION - Chạy yt-dlp search với bypass bảo mật
        /// </summary>
        private async Task<List<HuntedVideo>> RunYtDlpSearchAsync(string searchQuery, string platform, int maxItems = 40)
        {
            var videos = new List<HuntedVideo>();

            try
            {
                LogMessage?.Invoke(this, $"[{platform}] 🔄 Đang tìm kiếm (max {maxItems})...");

                var psi = new ProcessStartInfo
                {
                    FileName = ToolsManager.YtDlpPath,
                    ArgumentList = {
                        "--flat-playlist", "--dump-json", "--no-warnings", "--ignore-errors",
                        "--playlist-end", maxItems.ToString(), "--user-agent", UserAgents[0],
                        "--socket-timeout", "45", "--retries", "3", "--", searchQuery
                    },
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    StandardOutputEncoding = Encoding.UTF8
                };

                using var process = new Process { StartInfo = psi };
                var output = new StringBuilder();
                var errors = new StringBuilder();

                process.OutputDataReceived += (s, e) =>
                {
                    if (!string.IsNullOrEmpty(e.Data))
                    {
                        output.AppendLine(e.Data);
                    }
                };

                process.ErrorDataReceived += (s, e) =>
                {
                    if (!string.IsNullOrEmpty(e.Data))
                    {
                        errors.AppendLine(e.Data);
                    }
                };

                process.Start();
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();

                // Timeout 90 giây (tăng lên để đảm bảo search hoàn thành)
                var completed = await Task.Run(() => process.WaitForExit(90000));
                if (!completed)
                {
                    try { process.Kill(); } catch { }
                    LogMessage?.Invoke(this, $"[{platform}] ⚠️ Timeout sau 90 giây - thử giảm số lượng kết quả");
                }

                // Parse từng dòng JSON
                var lines = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
                LogMessage?.Invoke(this, $"[{platform}] 📦 Nhận được {lines.Length} kết quả");

                foreach (var line in lines)
                {
                    try
                    {
                        if (string.IsNullOrWhiteSpace(line) || !line.TrimStart().StartsWith("{"))
                            continue;

                        var json = JsonDocument.Parse(line);
                        var root = json.RootElement;

                        var video = new HuntedVideo
                        {
                            Platform = platform,
                            VideoId = GetSafeString(root, "id"),
                            Title = GetSafeString(root, "title"),
                            Author = GetSafeString(root, "uploader") ?? GetSafeString(root, "channel"),
                            ViewCount = GetSafeLong(root, "view_count"),
                            LikeCount = GetSafeLong(root, "like_count"),
                            Duration = TimeSpan.FromSeconds(GetSafeDouble(root, "duration")),
                            ThumbnailUrl = GetSafeString(root, "thumbnail"),
                            VideoUrl = GetSafeString(root, "url") ?? GetSafeString(root, "webpage_url"),
                            Description = GetSafeString(root, "description") ?? ""
                        };

                        // Fix URL cho Bilibili
                        if (platform == "Bilibili" && !string.IsNullOrEmpty(video.VideoId))
                        {
                            video.VideoUrl = $"https://www.bilibili.com/video/{video.VideoId}";
                        }

                        // Parse upload date
                        var uploadDate = GetSafeString(root, "upload_date");
                        if (!string.IsNullOrEmpty(uploadDate) && uploadDate.Length == 8)
                        {
                            try
                            {
                                video.PublishTime = DateTime.ParseExact(uploadDate, "yyyyMMdd", null);
                            }
                            catch { video.PublishTime = DateTime.Now; }
                        }

                        if (!string.IsNullOrEmpty(video.VideoId) && !string.IsNullOrEmpty(video.Title))
                        {
                            videos.Add(video);
                        }
                    }
                    catch (Exception ex)
                    {
                        // Skip invalid JSON lines
                        LogMessage?.Invoke(this, $"[{platform}] ⚠️ Parse line error: {ex.Message}");
                    }
                }

                if (errors.Length > 0 && videos.Count == 0)
                {
                    var errMsg = errors.ToString();
                    if (errMsg.Length > 200) errMsg = errMsg.Substring(0, 200);
                    LogMessage?.Invoke(this, $"[{platform}] ⚠️ Lỗi: {errMsg}");
                }
            }
            catch (Exception ex)
            {
                LogMessage?.Invoke(this, $"[{platform}] ❌ Lỗi tìm kiếm: {ex.Message}");
            }

            return videos;
        }

        /// <summary>
        /// 🚀 Extract từ URL cụ thể (playlist, channel, hashtag)
        /// </summary>
        private async Task<List<HuntedVideo>> RunYtDlpExtractAsync(string url, string platform, int maxItems = 20)
        {
            var videos = new List<HuntedVideo>();

            try
            {
                var args = $"\"{url}\" --flat-playlist --dump-json --no-warnings --ignore-errors " +
                           $"--playlist-items 1-{maxItems} " +
                           $"--user-agent \"{UserAgents[0]}\" " +
                           "--socket-timeout 30";

                LogMessage?.Invoke(this, $"[{platform}] 🔄 Extracting từ URL...");

                var psi = new ProcessStartInfo
                {
                    FileName = ToolsManager.YtDlpPath,
                    Arguments = args,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    StandardOutputEncoding = Encoding.UTF8
                };

                using var process = new Process { StartInfo = psi };
                var output = new StringBuilder();

                process.OutputDataReceived += (s, e) =>
                {
                    if (!string.IsNullOrEmpty(e.Data)) output.AppendLine(e.Data);
                };

                process.Start();
                process.BeginOutputReadLine();
                
                var completed = await Task.Run(() => process.WaitForExit(60000));
                if (!completed) process.Kill();

                var lines = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
                foreach (var line in lines)
                {
                    if (!line.TrimStart().StartsWith("{")) continue;
                    try
                    {
                        var json = JsonDocument.Parse(line);
                        var root = json.RootElement;

                        videos.Add(new HuntedVideo
                        {
                            Platform = platform,
                            VideoId = GetSafeString(root, "id"),
                            Title = GetSafeString(root, "title"),
                            Author = GetSafeString(root, "uploader") ?? GetSafeString(root, "channel"),
                            ViewCount = GetSafeLong(root, "view_count"),
                            LikeCount = GetSafeLong(root, "like_count"),
                            Duration = TimeSpan.FromSeconds(GetSafeDouble(root, "duration")),
                            ThumbnailUrl = GetSafeString(root, "thumbnail"),
                            VideoUrl = GetSafeString(root, "url") ?? GetSafeString(root, "webpage_url")
                        });
                    }
                    catch { }
                }
            }
            catch (Exception ex)
            {
                LogMessage?.Invoke(this, $"[{platform}] ❌ Extract error: {ex.Message}");
            }

            return videos;
        }

        #endregion

        #region 🔥 FALLBACK APIs (Khi yt-dlp không hoạt động)

        /// <summary>
        /// Fallback: Bilibili API trực tiếp
        /// </summary>
        private async Task<List<HuntedVideo>> HuntBilibiliApiAsync(string keyword, HuntOptions options)
        {
            var videos = new List<HuntedVideo>();

            try
            {
                LogMessage?.Invoke(this, $"[Bilibili] 🔄 Sử dụng Bilibili Search API...");

                var encodedKeyword = HttpUtility.UrlEncode(keyword);
                var searchUrl = $"https://api.bilibili.com/x/web-interface/search/type?search_type=video&keyword={encodedKeyword}&order=click&page=1&page_size=50";

                // Setup headers giống browser
                _httpClient.DefaultRequestHeaders.Remove("User-Agent");
                _httpClient.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UserAgents[0]);
                _httpClient.DefaultRequestHeaders.Remove("Referer");
                _httpClient.DefaultRequestHeaders.TryAddWithoutValidation("Referer", "https://search.bilibili.com/");
                _httpClient.DefaultRequestHeaders.Remove("Origin");
                _httpClient.DefaultRequestHeaders.TryAddWithoutValidation("Origin", "https://search.bilibili.com");
                _httpClient.DefaultRequestHeaders.Remove("Cookie");
                // Thêm cookie cơ bản để bypass anti-bot
                _httpClient.DefaultRequestHeaders.TryAddWithoutValidation("Cookie", $"buvid3={Guid.NewGuid()};");

                var response = await _httpClient.GetStringAsync(searchUrl);
                var json = JsonDocument.Parse(response);

                if (json.RootElement.TryGetProperty("code", out var codeElem) && codeElem.GetInt32() != 0)
                {
                    var msg = json.RootElement.TryGetProperty("message", out var msgElem) ? msgElem.GetString() : "Unknown";
                    LogMessage?.Invoke(this, $"[Bilibili] ⚠️ API Error (code: {codeElem.GetInt32()}): {msg}");
                    
                    // Nếu lỗi -412, thử lấy trending thay vì search
                    if (codeElem.GetInt32() == -412)
                    {
                        LogMessage?.Invoke(this, $"[Bilibili] 🔄 Bị rate limit, thử lấy trending...");
                        return await GetBilibiliTrendingAsync();
                    }
                    return videos;
                }

                if (json.RootElement.TryGetProperty("data", out var data) &&
                    data.TryGetProperty("result", out var results) &&
                    results.ValueKind == JsonValueKind.Array)
                {
                    LogMessage?.Invoke(this, $"[Bilibili] 📦 API trả về {results.GetArrayLength()} kết quả");

                    foreach (var item in results.EnumerateArray())
                    {
                        try
                        {
                            var viewCount = GetSafeLong(item, "play");
                            if (viewCount < options.MinViews) continue;

                            var video = new HuntedVideo
                            {
                                Platform = "Bilibili",
                                VideoId = GetSafeString(item, "bvid"),
                                Title = CleanHtmlTags(GetSafeString(item, "title")),
                                Author = GetSafeString(item, "author"),
                                ViewCount = viewCount,
                                LikeCount = GetSafeLong(item, "like"),
                                Duration = ParseDuration(GetSafeString(item, "duration")),
                                ThumbnailUrl = "https:" + GetSafeString(item, "pic"),
                                VideoUrl = $"https://www.bilibili.com/video/{GetSafeString(item, "bvid")}",
                                PublishTime = DateTimeOffset.FromUnixTimeSeconds(GetSafeLong(item, "pubdate")).DateTime,
                                Description = CleanHtmlTags(GetSafeString(item, "description"))
                            };

                            video.ViralScore = CalculateViralScore(video);
                            videos.Add(video);
                        }
                        catch { }
                    }

                    LogMessage?.Invoke(this, $"[Bilibili] ✓ Lọc được {videos.Count} video (>= {options.MinViews:N0} views)");
                }
            }
            catch (Exception ex)
            {
                LogMessage?.Invoke(this, $"[Bilibili] ❌ API Error: {ex.Message}");
            }

            return videos;
        }

        /// <summary>
        /// Lấy video trending từ Douyin
        /// </summary>
        private async Task<List<HuntedVideo>> GetDouyinTrendingAsync(string keyword, int maxItems = 20)
        {
            var videos = new List<HuntedVideo>();

            try
            {
                LogMessage?.Invoke(this, $"[Douyin] 🔄 Đang tìm kiếm: {keyword}");

                // Thử phương pháp 1: Dùng douyinsearch (giống bilisearch)
                try
                {
                    LogMessage?.Invoke(this, $"[Douyin] ⚡ Thử douyinsearch extractor...");
                    var searchQuery = $"douyinsearch{maxItems}:{keyword}";
                    
                    var args = $"\"{searchQuery}\" --flat-playlist --dump-json --no-warnings --ignore-errors " +
                               $"--user-agent \"{UserAgents[2]}\" " +
                               "--socket-timeout 45 --retries 3";

                    var psi = new ProcessStartInfo
                    {
                        FileName = ToolsManager.YtDlpPath,
                        Arguments = args,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        StandardOutputEncoding = Encoding.UTF8
                    };

                    using var process = new Process { StartInfo = psi };
                    var output = new StringBuilder();
                    var errors = new StringBuilder();

                    process.OutputDataReceived += (s, e) =>
                    {
                        if (!string.IsNullOrEmpty(e.Data)) output.AppendLine(e.Data);
                    };
                    
                    process.ErrorDataReceived += (s, e) =>
                    {
                        if (!string.IsNullOrEmpty(e.Data)) errors.AppendLine(e.Data);
                    };

                    process.Start();
                    process.BeginOutputReadLine();
                    process.BeginErrorReadLine();
                    
                    var completed = await Task.Run(() => process.WaitForExit(60000));
                    if (!completed) 
                    {
                        process.Kill();
                        LogMessage?.Invoke(this, "[Douyin] ⏱️ Timeout");
                    }

                    var lines = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
                    foreach (var line in lines)
                    {
                        if (!line.TrimStart().StartsWith("{")) continue;
                        try
                        {
                            var json = JsonDocument.Parse(line);
                            var root = json.RootElement;

                            videos.Add(new HuntedVideo
                            {
                                Platform = "Douyin",
                                VideoId = GetSafeString(root, "id"),
                                Title = GetSafeString(root, "title") ?? GetSafeString(root, "description") ?? "Untitled",
                                Author = GetSafeString(root, "uploader") ?? GetSafeString(root, "channel") ?? "Unknown",
                                ViewCount = GetSafeLong(root, "view_count"),
                                LikeCount = GetSafeLong(root, "like_count"),
                                Duration = TimeSpan.FromSeconds(GetSafeDouble(root, "duration")),
                                ThumbnailUrl = GetSafeString(root, "thumbnail"),
                                VideoUrl = GetSafeString(root, "webpage_url") ?? GetSafeString(root, "url")
                            });
                        }
                        catch { }
                    }
                    
                    if (videos.Count > 0)
                    {
                        LogMessage?.Invoke(this, $"[Douyin] ✓ douyinsearch tìm thấy {videos.Count} video");
                        return videos;
                    }
                    else
                    {
                        var errorMsg = errors.ToString();
                        if (!string.IsNullOrEmpty(errorMsg))
                        {
                            LogMessage?.Invoke(this, $"[Douyin] ⚠️ douyinsearch error: {errorMsg.Substring(0, Math.Min(200, errorMsg.Length))}");
                        }
                    }
                }
                catch (Exception ex)
                {
                    LogMessage?.Invoke(this, $"[Douyin] ⚠️ douyinsearch failed: {ex.Message}");
                }

                // Fallback: Thử search URL trực tiếp
                LogMessage?.Invoke(this, $"[Douyin] 🔄 Thử phương pháp dự phòng (search URL)...");
                var searchUrl = $"https://www.douyin.com/search/{HttpUtility.UrlEncode(keyword)}";
                
                var args2 = $"\"{searchUrl}\" --flat-playlist --dump-json --no-warnings --ignore-errors " +
                           $"--playlist-end {maxItems} " +
                           $"--user-agent \"{UserAgents[2]}\" " +
                           "--socket-timeout 45 --retries 3";

                var psi2 = new ProcessStartInfo
                {
                    FileName = ToolsManager.YtDlpPath,
                    Arguments = args2,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    StandardOutputEncoding = Encoding.UTF8
                };

                using var process2 = new Process { StartInfo = psi2 };
                var output2 = new StringBuilder();

                process2.OutputDataReceived += (s, e) =>
                {
                    if (!string.IsNullOrEmpty(e.Data)) output2.AppendLine(e.Data);
                };

                process2.Start();
                process2.BeginOutputReadLine();
                
                var completed2 = await Task.Run(() => process2.WaitForExit(60000));
                if (!completed2) process2.Kill();

                var lines2 = output2.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
                foreach (var line in lines2)
                {
                    if (!line.TrimStart().StartsWith("{")) continue;
                    try
                    {
                        var json = JsonDocument.Parse(line);
                        var root = json.RootElement;

                        videos.Add(new HuntedVideo
                        {
                            Platform = "Douyin",
                            VideoId = GetSafeString(root, "id"),
                            Title = GetSafeString(root, "title") ?? GetSafeString(root, "description") ?? "Untitled",
                            Author = GetSafeString(root, "uploader") ?? GetSafeString(root, "channel") ?? "Unknown",
                            ViewCount = GetSafeLong(root, "view_count"),
                            LikeCount = GetSafeLong(root, "like_count"),
                            Duration = TimeSpan.FromSeconds(GetSafeDouble(root, "duration")),
                            ThumbnailUrl = GetSafeString(root, "thumbnail"),
                            VideoUrl = GetSafeString(root, "webpage_url") ?? GetSafeString(root, "url")
                        });
                    }
                    catch { }
                }

                LogMessage?.Invoke(this, $"[Douyin] 📦 Tổng cộng tìm được {videos.Count} video");
            }
            catch (Exception ex)
            {
                LogMessage?.Invoke(this, $"[Douyin] ❌ Error: {ex.Message}");
            }

            return videos;
        }

        #endregion

        #region 📥 DOWNLOAD VIDEO - Best Quality

        /// <summary>
        /// 📥 Tải video với chất lượng cao nhất (bypass bảo mật)
        /// </summary>
        public async Task<string> DownloadVideoAsync(HuntedVideo video, string outputFolder)
        {
            var safeTitle = SanitizeFileName(video.Title);
            var outputPath = Path.Combine(outputFolder, $"{video.Platform}_{safeTitle}.mp4");

            LogMessage?.Invoke(this, $"📥 Đang tải: {video.Title}");
            LogMessage?.Invoke(this, $"⚡ Bypass bảo mật và tải chất lượng cao nhất...");

            try
            {
                // yt-dlp với các options tối ưu để bypass và tải best quality
                var args = new StringBuilder();
                args.Append($"\"{video.VideoUrl}\" ");
                args.Append($"-o \"{outputPath}\" ");
                args.Append("--format \"bestvideo[ext=mp4]+bestaudio[ext=m4a]/best[ext=mp4]/best\" ");
                args.Append("--merge-output-format mp4 ");
                args.Append("--no-warnings ");
                args.Append("--no-playlist ");
                args.Append($"--user-agent \"{UserAgents[0]}\" ");

                // Platform-specific bypass options
                if (video.Platform == "Bilibili")
                {
                    args.Append("--referer \"https://www.bilibili.com\" ");
                    args.Append("--add-header \"Origin:https://www.bilibili.com\" ");
                }
                else if (video.Platform == "Douyin" || video.Platform == "TikTok")
                {
                    args.Append("--extractor-args \"tiktok:api_hostname=api22-normal-c-alisg.tiktokv.com\" ");
                }
                else if (video.Platform == "YouTube")
                {
                    args.Append("--extractor-args \"youtube:player_client=android\" ");
                }

                var psi = new ProcessStartInfo
                {
                    FileName = ToolsManager.YtDlpPath,
                    Arguments = args.ToString(),
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    StandardOutputEncoding = Encoding.UTF8
                };

                using var process = new Process { StartInfo = psi };

                process.OutputDataReceived += (s, e) =>
                {
                    if (!string.IsNullOrEmpty(e.Data))
                    {
                        // Parse progress
                        if (e.Data.Contains("%"))
                        {
                            var match = Regex.Match(e.Data, @"(\d+\.?\d*)%");
                            if (match.Success && double.TryParse(match.Groups[1].Value, out var progress))
                            {
                                ProgressChanged?.Invoke(this, progress);
                            }
                        }
                        LogMessage?.Invoke(this, $"📥 {e.Data}");
                    }
                };

                process.ErrorDataReceived += (s, e) =>
                {
                    if (!string.IsNullOrEmpty(e.Data) && !e.Data.Contains("WARNING"))
                    {
                        LogMessage?.Invoke(this, $"⚠️ {e.Data}");
                    }
                };

                process.Start();
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();

                await process.WaitForExitAsync();

                if (process.ExitCode == 0 && File.Exists(outputPath))
                {
                    var fileInfo = new FileInfo(outputPath);
                    LogMessage?.Invoke(this, $"✅ Đã tải xong: {fileInfo.Length / 1024 / 1024:F1} MB");
                    return outputPath;
                }
                else
                {
                    throw new Exception($"yt-dlp exit code: {process.ExitCode}");
                }
            }
            catch (Exception ex)
            {
                LogMessage?.Invoke(this, $"❌ Lỗi tải: {ex.Message}");
                throw;
            }
        }

        /// <summary>
        /// 📥 Tải hàng loạt video
        /// </summary>
        public async Task<List<string>> DownloadBatchAsync(IEnumerable<HuntedVideo> videos, string outputFolder)
        {
            var paths = new List<string>();
            var videoList = videos.ToList();

            for (int i = 0; i < videoList.Count; i++)
            {
                try
                {
                    LogMessage?.Invoke(this, $"📦 Đang tải {i + 1}/{videoList.Count}...");
                    var path = await DownloadVideoAsync(videoList[i], outputFolder);
                    paths.Add(path);
                }
                catch (Exception ex)
                {
                    LogMessage?.Invoke(this, $"❌ Lỗi tải video {i + 1}: {ex.Message}");
                }
            }

            return paths;
        }

        #endregion

        #region 🔥 HOT KEYWORDS & TRENDING

        /// <summary>
        /// Lấy từ khóa hot từ Bilibili
        /// </summary>
        public async Task<List<string>> GetBilibiliHotKeywordsAsync()
        {
            var keywords = new List<string>();

            try
            {
                var url = "https://api.bilibili.com/x/web-interface/search/square?limit=10";

                _httpClient.DefaultRequestHeaders.Remove("User-Agent");
                _httpClient.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UserAgents[0]);

                var response = await _httpClient.GetStringAsync(url);
                var json = JsonDocument.Parse(response);

                if (json.RootElement.TryGetProperty("data", out var data) &&
                    data.TryGetProperty("trending", out var trending) &&
                    trending.TryGetProperty("list", out var list))
                {
                    foreach (var item in list.EnumerateArray())
                    {
                        if (item.TryGetProperty("keyword", out var kw))
                        {
                            keywords.Add(kw.GetString() ?? "");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                LogMessage?.Invoke(this, $"❌ Lỗi lấy hot keywords: {ex.Message}");
            }

            return keywords;
        }

        /// <summary>
        /// Lấy trending từ Bilibili
        /// </summary>
        public async Task<List<HuntedVideo>> GetBilibiliTrendingAsync()
        {
            var videos = new List<HuntedVideo>();

            try
            {
                LogMessage?.Invoke(this, "[Bilibili] 🔥 Đang lấy video trending...");

                var url = "https://api.bilibili.com/x/web-interface/ranking/v2?rid=0&type=all";

                _httpClient.DefaultRequestHeaders.Remove("User-Agent");
                _httpClient.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UserAgents[0]);

                var response = await _httpClient.GetStringAsync(url);
                var json = JsonDocument.Parse(response);

                if (json.RootElement.TryGetProperty("data", out var data) &&
                    data.TryGetProperty("list", out var list))
                {
                    foreach (var item in list.EnumerateArray())
                    {
                        try
                        {
                            var stat = item.GetProperty("stat");
                            var owner = item.GetProperty("owner");

                            var video = new HuntedVideo
                            {
                                Platform = "Bilibili",
                                VideoId = GetSafeString(item, "bvid"),
                                Title = GetSafeString(item, "title"),
                                Author = GetSafeString(owner, "name"),
                                ViewCount = GetSafeLong(stat, "view"),
                                LikeCount = GetSafeLong(stat, "like"),
                                Duration = TimeSpan.FromSeconds(GetSafeDouble(item, "duration")),
                                ThumbnailUrl = GetSafeString(item, "pic"),
                                VideoUrl = $"https://www.bilibili.com/video/{GetSafeString(item, "bvid")}",
                                Description = GetSafeString(item, "desc")
                            };

                            video.ViralScore = CalculateViralScore(video);
                            videos.Add(video);
                        }
                        catch { }
                    }
                }

                LogMessage?.Invoke(this, $"[Bilibili] ✓ Lấy được {videos.Count} video trending");
            }
            catch (Exception ex)
            {
                LogMessage?.Invoke(this, $"[Bilibili] ❌ Lỗi: {ex.Message}");
            }

            return videos;
        }

        #endregion

        #region 🎯 HUNT ALL PLATFORMS

        /// <summary>
        /// Săn video từ tất cả platform được chọn
        /// </summary>
        public async Task<HuntResult> HuntAllPlatformsAsync(string keyword, HuntOptions options)
        {
            var result = new HuntResult { Keyword = keyword };
            var tasks = new List<Task<List<HuntedVideo>>>();

            // Kiểm tra có platform nào được chọn không
            if (options.Platforms == null || options.Platforms.Count == 0)
            {
                LogMessage?.Invoke(this, $"⚠️ Chưa chọn nền tảng nào! Mặc định sử dụng Bilibili và YouTube...");
                options.Platforms = new List<string> { "Bilibili", "YouTube" };
            }

            LogMessage?.Invoke(this, $"🎯 Bắt đầu săn: \"{keyword}\" trên {options.Platforms.Count} nền tảng ({string.Join(", ", options.Platforms)})...");

            if (options.Platforms.Contains("Bilibili"))
            {
                tasks.Add(HuntBilibiliAsync(keyword, options));
            }

            if (options.Platforms.Contains("Douyin"))
            {
                tasks.Add(HuntDouyinAsync(keyword, options));
            }

            if (options.Platforms.Contains("TikTok"))
            {
                tasks.Add(HuntTikTokAsync(keyword, options));
            }

            if (options.Platforms.Contains("YouTube"))
            {
                tasks.Add(HuntYouTubeShortsAsync(keyword, options));
            }

            // Chạy tất cả tasks song song
            try
            {
                var allResults = await Task.WhenAll(tasks);

                foreach (var videos in allResults)
                {
                    result.Videos.AddRange(videos);
                }
            }
            catch (Exception ex)
            {
                LogMessage?.Invoke(this, $"⚠️ Một số platform gặp lỗi: {ex.Message}");
            }

            // Sort by viral score
            result.Videos = result.Videos
                .OrderByDescending(v => v.ViralScore)
                .Take(options.MaxResults)
                .ToList();

            LogMessage?.Invoke(this, $"✅ Hoàn thành! Tìm được {result.Videos.Count} video viral.");

            return result;
        }

        #endregion

        #region 🛠️ HELPER METHODS

        private double CalculateViralScore(HuntedVideo video)
        {
            // Viral score dựa trên views, likes, và độ mới
            double viewScore = Math.Log10(Math.Max(video.ViewCount, 1)) * 10;
            double likeScore = Math.Log10(Math.Max(video.LikeCount, 1)) * 5;

            // Bonus cho video mới (< 7 ngày)
            double ageBonus = 0;
            if (video.PublishTime > DateTime.Now.AddDays(-7))
            {
                ageBonus = 20;
            }
            else if (video.PublishTime > DateTime.Now.AddDays(-30))
            {
                ageBonus = 10;
            }

            // Engagement rate bonus
            double engagementBonus = 0;
            if (video.ViewCount > 0)
            {
                var engagementRate = (double)video.LikeCount / video.ViewCount;
                if (engagementRate > 0.1) engagementBonus = 15;
                else if (engagementRate > 0.05) engagementBonus = 10;
                else if (engagementRate > 0.02) engagementBonus = 5;
            }

            return viewScore + likeScore + ageBonus + engagementBonus;
        }

        private static string GetSafeString(JsonElement element, string propertyName)
        {
            try
            {
                if (element.TryGetProperty(propertyName, out var prop))
                {
                    return prop.ValueKind == JsonValueKind.String ? prop.GetString() ?? "" : prop.ToString();
                }
            }
            catch { }
            return "";
        }

        private static long GetSafeLong(JsonElement element, string propertyName)
        {
            try
            {
                if (element.TryGetProperty(propertyName, out var prop))
                {
                    return prop.ValueKind switch
                    {
                        JsonValueKind.Number => prop.GetInt64(),
                        JsonValueKind.String => long.TryParse(prop.GetString(), out var v) ? v : 0,
                        _ => 0
                    };
                }
            }
            catch { }
            return 0;
        }

        private static double GetSafeDouble(JsonElement element, string propertyName)
        {
            try
            {
                if (element.TryGetProperty(propertyName, out var prop))
                {
                    return prop.ValueKind switch
                    {
                        JsonValueKind.Number => prop.GetDouble(),
                        JsonValueKind.String => double.TryParse(prop.GetString(), out var v) ? v : 0,
                        _ => 0
                    };
                }
            }
            catch { }
            return 0;
        }

        private static TimeSpan ParseDuration(string? duration)
        {
            if (string.IsNullOrEmpty(duration)) return TimeSpan.Zero;

            try
            {
                // Format: "mm:ss" or "hh:mm:ss"
                var parts = duration.Split(':');
                if (parts.Length == 2)
                {
                    return new TimeSpan(0, int.Parse(parts[0]), int.Parse(parts[1]));
                }
                else if (parts.Length == 3)
                {
                    return new TimeSpan(int.Parse(parts[0]), int.Parse(parts[1]), int.Parse(parts[2]));
                }
            }
            catch { }

            return TimeSpan.Zero;
        }

        private static string CleanHtmlTags(string? text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            return Regex.Replace(text, "<.*?>", "").Trim();
        }

        private static string SanitizeFileName(string fileName)
        {
            var invalid = Path.GetInvalidFileNameChars();
            var clean = new string(fileName.Where(c => !invalid.Contains(c)).ToArray());
            return clean.Length > 100 ? clean.Substring(0, 100) : clean;
        }

        #endregion

        #region 🌐 AUTO TRANSLATION (Tiếng Việt/Anh → Tiếng Trung)

        /// <summary>
        /// Kiểm tra text có phải tiếng Trung không
        /// </summary>
        private static bool IsChineseText(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            
            // Đếm số ký tự Trung Quốc
            int chineseCount = 0;
            int totalChars = 0;
            
            foreach (char c in text)
            {
                // Bỏ qua khoảng trắng và ký tự đặc biệt
                if (!char.IsWhiteSpace(c) && !char.IsPunctuation(c))
                {
                    totalChars++;
                    // Unicode range cho tiếng Trung: 4E00-9FFF (CJK Unified Ideographs)
                    if (c >= 0x4E00 && c <= 0x9FFF)
                    {
                        chineseCount++;
                    }
                }
            }

            // Nếu > 30% là tiếng Trung thì coi như là tiếng Trung
            return totalChars > 0 && (double)chineseCount / totalChars > 0.3;
        }

        /// <summary>
        /// Dịch text sang tiếng Trung (Simplified Chinese)
        /// Sử dụng nhiều API miễn phí với fallback
        /// </summary>
        private async Task<string> TranslateToChineseAsync(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return text;

            LogMessage?.Invoke(this, $"[Dịch] 🔄 Đang dịch: \"{text}\"");

            // Thử Google Translate trước
            try
            {
                var translated = await TranslateViaGoogleAsync(text);
                if (!string.IsNullOrEmpty(translated) && translated != text)
                {
                    LogMessage?.Invoke(this, $"[Dịch] ✓ Google Translate: \"{translated}\"");
                    return translated;
                }
            }
            catch (Exception ex)
            {
                LogMessage?.Invoke(this, $"[Dịch] ⚠️ Google Translate lỗi: {ex.Message}");
            }

            // Fallback 1: MyMemory API
            try
            {
                var translated = await TranslateViaMyMemoryAsync(text);
                if (!string.IsNullOrEmpty(translated) && translated != text)
                {
                    LogMessage?.Invoke(this, $"[Dịch] ✓ MyMemory: \"{translated}\"");
                    return translated;
                }
            }
            catch (Exception ex)
            {
                LogMessage?.Invoke(this, $"[Dịch] ⚠️ MyMemory lỗi: {ex.Message}");
            }

            // Fallback 2: Sử dụng từ điển cơ bản
            var basicTranslation = GetBasicTranslation(text);
            if (!string.IsNullOrEmpty(basicTranslation))
            {
                LogMessage?.Invoke(this, $"[Dịch] ✓ Từ điển cơ bản: \"{basicTranslation}\"");
                return basicTranslation;
            }

            // Nếu tất cả đều fail, trả về text gốc
            LogMessage?.Invoke(this, $"[Dịch] ⚠️ Không thể dịch, sử dụng từ khóa gốc");
            return text;
        }

        /// <summary>
        /// Google Translate API
        /// </summary>
        private async Task<string> TranslateViaGoogleAsync(string text)
        {
            var encodedText = HttpUtility.UrlEncode(text);
            // sl=auto: tự động detect ngôn ngữ nguồn
            // tl=zh-CN: dịch sang tiếng Trung giản thể
            var url = $"https://translate.googleapis.com/translate_a/single?client=gtx&sl=auto&tl=zh-CN&dt=t&q={encodedText}";

            var response = await _httpClient.GetStringAsync(url);
            return ParseGoogleTranslateResponse(response);
        }

        /// <summary>
        /// MyMemory Translation API (miễn phí, không cần key)
        /// </summary>
        private async Task<string> TranslateViaMyMemoryAsync(string text)
        {
            var encodedText = HttpUtility.UrlEncode(text);
            // MyMemory API endpoint (1000 words/day miễn phí)
            var url = $"https://api.mymemory.translated.net/get?q={encodedText}&langpair=vi|zh-CN";

            var response = await _httpClient.GetStringAsync(url);
            var json = JsonDocument.Parse(response);
            
            if (json.RootElement.TryGetProperty("responseData", out var data))
            {
                if (data.TryGetProperty("translatedText", out var translated))
                {
                    return translated.GetString() ?? text;
                }
            }

            return text;
        }

        /// <summary>
        /// Từ điển cơ bản cho các từ khóa phổ biến
        /// </summary>
        private static string GetBasicTranslation(string text)
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                // Chủ đề phổ biến
                ["ẩm thực"] = "美食",
                ["du lịch"] = "旅游",
                ["âm nhạc"] = "音乐",
                ["game"] = "游戏",
                ["thể thao"] = "体育",
                ["thời trang"] = "时尚",
                ["công nghệ"] = "科技",
                ["làm đẹp"] = "美容",
                ["học tập"] = "学习",
                ["giải trí"] = "娱乐",
                ["phim ảnh"] = "电影",
                ["động vật"] = "动物",
                ["hài hước"] = "搞笑",
                ["tin tức"] = "新闻",
                ["review"] = "评测",
                ["vlog"] = "日常",
                ["dancing"] = "舞蹈",
                ["nhảy múa"] = "舞蹈",
                ["ca sĩ"] = "歌手",
                ["diễn viên"] = "演员",
                ["streamer"] = "主播",
                ["makeup"] = "化妆",
                ["trang điểm"] = "化妆",
                ["nấu ăn"] = "做饭",
                ["vẽ"] = "绘画",
                ["nhiếp ảnh"] = "摄影",
                ["xe"] = "汽车",
                ["moto"] = "摩托",
                ["smartphone"] = "智能手机",
                ["laptop"] = "笔记本",
                ["ai"] = "人工智能",
                ["anime"] = "动漫",
                ["cosplay"] = "角色扮演",
                ["funny"] = "搞笑",
                ["cute"] = "可爱",
                ["viral"] = "病毒式传播",
                ["trend"] = "趋势",
                ["hot"] = "热门",
                
                // Từ khóa hành động
                ["cách"] = "如何",
                ["làm"] = "做",
                ["học"] = "学",
                ["top"] = "排行",
                ["best"] = "最好",
                ["mới"] = "新",
                ["hay"] = "好",
                ["đẹp"] = "美",
                ["ngon"] = "好吃",
            };

            // Thử tìm exact match
            if (dict.TryGetValue(text, out var translation))
            {
                return translation;
            }

            // Thử tìm partial match (từng từ)
            var words = text.ToLower().Split(new[] { ' ', ',', '.', '-', '_' }, StringSplitOptions.RemoveEmptyEntries);
            var translatedWords = new List<string>();
            
            foreach (var word in words)
            {
                if (dict.TryGetValue(word, out var wordTranslation))
                {
                    translatedWords.Add(wordTranslation);
                }
            }

            if (translatedWords.Count > 0)
            {
                return string.Join(" ", translatedWords);
            }

            return "";
        }

        /// <summary>
        /// Parse response từ Google Translate API
        /// </summary>
        private static string ParseGoogleTranslateResponse(string response)
        {
            try
            {
                // Response format: [[["translated text","original text",null,null,x],...],null,"vi"]
                // Có thể có nhiều segments nếu text dài
                
                var result = new StringBuilder();
                var json = JsonDocument.Parse(response);
                var root = json.RootElement;

                if (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0)
                {
                    var translations = root[0];
                    if (translations.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var segment in translations.EnumerateArray())
                        {
                            if (segment.ValueKind == JsonValueKind.Array && segment.GetArrayLength() > 0)
                            {
                                var translatedText = segment[0].GetString();
                                if (!string.IsNullOrEmpty(translatedText))
                                {
                                    result.Append(translatedText);
                                }
                            }
                        }
                    }
                }

                return result.ToString();
            }
            catch
            {
                return "";
            }
        }

        #endregion
    }

    #region 📦 DATA MODELS

    public class HuntedVideo
    {
        public string Platform { get; set; } = "";
        public string VideoId { get; set; } = "";
        public string Title { get; set; } = "";
        public string Author { get; set; } = "";
        public long ViewCount { get; set; }
        public long LikeCount { get; set; }
        public long CommentCount { get; set; }
        public long ShareCount { get; set; }
        public TimeSpan Duration { get; set; }
        public string ThumbnailUrl { get; set; } = "";
        public string VideoUrl { get; set; } = "";
        public DateTime PublishTime { get; set; } = DateTime.Now;
        public string Description { get; set; } = "";
        public List<string> Tags { get; set; } = new();
        public double ViralScore { get; set; }
        public bool IsSelected { get; set; }

        // Display properties
        public string DurationDisplay => Duration.TotalHours >= 1
            ? Duration.ToString(@"hh\:mm\:ss")
            : Duration.ToString(@"mm\:ss");

        public string ViewsDisplay => ViewCount switch
        {
            >= 1_000_000 => $"{ViewCount / 1_000_000.0:F1}M",
            >= 1_000 => $"{ViewCount / 1_000.0:F1}K",
            _ => ViewCount.ToString()
        };

        public string ViralScoreDisplay => $"{ViralScore:F0}🔥";
    }

    public class HuntOptions
    {
        public long MinViews { get; set; } = 1000;
        public int MaxResults { get; set; } = 20;
        public List<string> Platforms { get; set; } = new() { "Bilibili", "Douyin", "TikTok" };
        public bool OnlyShorts { get; set; } = true;
        public int MaxDurationSeconds { get; set; } = 180;
    }

    public class HuntResult
    {
        public string Keyword { get; set; } = "";
        public List<HuntedVideo> Videos { get; set; } = new();
        public DateTime HuntTime { get; set; } = DateTime.Now;
    }

    #endregion
}
