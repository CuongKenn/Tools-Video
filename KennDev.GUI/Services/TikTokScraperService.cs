using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Playwright;

namespace KennDev.VideoTools.Services
{
    /// <summary>
    /// 🎯 TikTok Scraper - Sử dụng Playwright để scrape TikTok search
    /// Giải pháp THAY THẾ yt-dlp vì yt-dlp không hỗ trợ TikTok search
    /// </summary>
    public class TikTokScraperService : IAsyncDisposable
    {
        private IPlaywright? _playwright;
        private IBrowser? _browser;
        private bool _isInitialized;
        private readonly SemaphoreSlim _initLock = new(1, 1);

        public event EventHandler<string>? LogMessage;

        /// <summary>
        /// Khởi tạo Playwright browser (lazy initialization)
        /// </summary>
        private async Task EnsureInitializedAsync()
        {
            if (_isInitialized) return;

            await _initLock.WaitAsync();
            try
            {
                if (_isInitialized) return;

                // Log removed - không hiện chi tiết kỹ thuật
                
                _playwright = await Playwright.CreateAsync();
                
                // Dùng Chromium headless để scrape
                _browser = await _playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
                {
                    Channel = OperatingSystem.IsMacOS() ? "chrome" : null,
                    Headless = true, // Chạy ẩn, không hiện cửa sổ browser
                    ChromiumSandbox = OperatingSystem.IsMacOS(),
                    Args = OperatingSystem.IsMacOS() ? Array.Empty<string>() : new[]
                    {
                        "--disable-blink-features=AutomationControlled",
                        "--disable-infobars",
                        "--no-sandbox"
                    }
                });

                _isInitialized = true;
                // Log removed - không hiện chi tiết kỹ thuật
            }
            catch (Exception ex)
            {
                LogMessage?.Invoke(this, $"[TikTok Scraper] ❌ Lỗi khởi tạo: {ex.Message}");
                LogMessage?.Invoke(this, "[TikTok Scraper] 💡 Vui lòng cài đặt lại ứng dụng");
                throw;
            }
            finally
            {
                _initLock.Release();
            }
        }

        /// <summary>
        /// 🔍 Tìm kiếm video TikTok theo keyword
        /// </summary>
        public async Task<List<TikTokVideo>> SearchVideosAsync(string keyword, int maxResults = 20, CancellationToken cancellationToken = default)
        {
            var videos = new List<TikTokVideo>();

            try
            {
                await EnsureInitializedAsync();
                if (_browser == null) return videos;

                LogMessage?.Invoke(this, $"[TikTok Scraper] 🔍 Đang tìm kiếm: \"{keyword}\"...");

                // Tạo context mới với user agent giả lập
                var context = await _browser.NewContextAsync(new BrowserNewContextOptions
                {
                    UserAgent = OperatingSystem.IsMacOS() ? null : "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36",
                    ViewportSize = new ViewportSize { Width = 1920, Height = 1080 },
                    Locale = "en-US"
                });

                var page = await context.NewPageAsync();

                try
                {
                    // Navigate đến trang search TikTok
                    var searchUrl = $"https://www.tiktok.com/search/video?q={Uri.EscapeDataString(keyword)}";
                    LogMessage?.Invoke(this, $"[TikTok Scraper] 🔄 Đang mở: {searchUrl}");
                    
                    await page.GotoAsync(searchUrl, new PageGotoOptions
                    {
                        WaitUntil = WaitUntilState.DOMContentLoaded,
                        Timeout = 30000
                    });

                    // Đợi nội dung load
                    await page.WaitForTimeoutAsync(3000);

                    // Scroll để load thêm video (lazy loading)
                    LogMessage?.Invoke(this, "[TikTok Scraper] 🔄 Đang scroll để load thêm video...");
                    for (int i = 0; i < 3; i++)
                    {
                        await page.EvaluateAsync("window.scrollBy(0, window.innerHeight)");
                        await page.WaitForTimeoutAsync(1500);
                        
                        if (cancellationToken.IsCancellationRequested) break;
                    }

                    // Extract video data từ DOM
                    LogMessage?.Invoke(this, "[TikTok Scraper] 🔄 Đang extract video data...");
                    
                    var videoElements = await page.QuerySelectorAllAsync("[data-e2e='search_video-item'], [class*='DivVideoItemContainer'], [class*='search-card']");
                    
                    if (videoElements.Count == 0)
                    {
                        // Fallback: Tìm tất cả links đến video
                        videoElements = await page.QuerySelectorAllAsync("a[href*='/video/']");
                    }

                    LogMessage?.Invoke(this, $"[TikTok Scraper] 📦 Tìm thấy {videoElements.Count} video elements");

                    foreach (var element in videoElements.Take(maxResults))
                    {
                        try
                        {
                            // Lấy link video
                            var href = await element.GetAttributeAsync("href");
                            if (string.IsNullOrEmpty(href))
                            {
                                var link = await element.QuerySelectorAsync("a[href*='/video/']");
                                href = link != null ? await link.GetAttributeAsync("href") : null;
                            }

                            if (string.IsNullOrEmpty(href) || !href.Contains("/video/")) continue;

                            // Parse video ID từ URL
                            var videoIdMatch = Regex.Match(href, @"/video/(\d+)");
                            if (!videoIdMatch.Success) continue;

                            var videoId = videoIdMatch.Groups[1].Value;

                            // Lấy thông tin khác
                            var titleElement = await element.QuerySelectorAsync("[class*='title'], [class*='desc'], span");
                            var title = titleElement != null ? await titleElement.TextContentAsync() : $"TikTok Video {videoId}";

                            var authorElement = await element.QuerySelectorAsync("a[href*='/@'], [class*='author'], [class*='username']");
                            var authorHref = authorElement != null ? await authorElement.GetAttributeAsync("href") : "";
                            var authorText = authorElement != null ? await authorElement.TextContentAsync() : "";
                            var author = !string.IsNullOrEmpty(authorText) ? authorText : ExtractUsername(authorHref);

                            // Lấy view count
                            var viewElement = await element.QuerySelectorAsync("[class*='view'], [class*='play'], strong");
                            var viewText = viewElement != null ? await viewElement.TextContentAsync() : "0";
                            var viewCount = ParseViewCount(viewText ?? "0");

                            // Lấy thumbnail
                            var imgElement = await element.QuerySelectorAsync("img");
                            var thumbnail = imgElement != null ? await imgElement.GetAttributeAsync("src") : "";

                            var video = new TikTokVideo
                            {
                                VideoId = videoId,
                                Title = CleanText(title ?? $"Video {videoId}"),
                                Author = CleanText(author),
                                ViewCount = viewCount,
                                ThumbnailUrl = thumbnail ?? "",
                                VideoUrl = href.StartsWith("http") ? href : $"https://www.tiktok.com{href}"
                            };

                            // Tránh duplicate
                            if (!videos.Any(v => v.VideoId == video.VideoId))
                            {
                                videos.Add(video);
                            }
                        }
                        catch (Exception ex)
                        {
                            LogMessage?.Invoke(this, $"[TikTok Scraper] ⚠️ Lỗi parse element: {ex.Message}");
                        }
                    }

                    // Nếu không tìm được từ elements, thử parse từ page content
                    if (videos.Count == 0)
                    {
                        LogMessage?.Invoke(this, "[TikTok Scraper] 🔄 Thử phương pháp khác: parse HTML...");
                        videos = await ExtractFromPageContentAsync(page, maxResults);
                    }

                    LogMessage?.Invoke(this, $"[TikTok Scraper] ✓ Tổng cộng {videos.Count} video");
                }
                finally
                {
                    await page.CloseAsync();
                    await context.CloseAsync();
                }
            }
            catch (PlaywrightException ex)
            {
                LogMessage?.Invoke(this, $"[TikTok Scraper] ❌ Lỗi: {ex.Message}");
                
                if (ex.Message.Contains("Executable doesn't exist") || ex.Message.Contains("browser"))
                {
                    LogMessage?.Invoke(this, "[TikTok Scraper] 💡 Công cụ chưa được cài đặt!");
                    LogMessage?.Invoke(this, "[TikTok Scraper] Vui lòng cài đặt lại ứng dụng");
                }
            }
            catch (Exception ex)
            {
                LogMessage?.Invoke(this, $"[TikTok Scraper] ❌ Lỗi: {ex.Message}");
            }

            return videos;
        }

        /// <summary>
        /// Extract video từ page content (fallback)
        /// </summary>
        private async Task<List<TikTokVideo>> ExtractFromPageContentAsync(IPage page, int maxResults)
        {
            var videos = new List<TikTokVideo>();

            try
            {
                // Lấy tất cả links video từ page
                var links = await page.EvaluateAsync<List<Dictionary<string, string>>>("""
                    () => {
                        const results = [];
                        const links = document.querySelectorAll('a[href*="/video/"]');
                        links.forEach(link => {
                            const href = link.href;
                            const text = link.textContent || '';
                            const img = link.querySelector('img');
                            const thumbnail = img ? img.src : '';
                            
                            results.push({
                                href: href,
                                text: text.substring(0, 200),
                                thumbnail: thumbnail
                            });
                        });
                        return results;
                    }
                """);

                foreach (var link in links.Take(maxResults))
                {
                    var href = link.GetValueOrDefault("href", "");
                    if (string.IsNullOrEmpty(href)) continue;

                    var videoIdMatch = Regex.Match(href, @"/video/(\d+)");
                    if (!videoIdMatch.Success) continue;

                    var videoId = videoIdMatch.Groups[1].Value;
                    
                    // Extract username từ URL
                    var usernameMatch = Regex.Match(href, @"/@([^/]+)/video/");
                    var author = usernameMatch.Success ? usernameMatch.Groups[1].Value : "unknown";

                    var video = new TikTokVideo
                    {
                        VideoId = videoId,
                        Title = CleanText(link.GetValueOrDefault("text", $"Video {videoId}")),
                        Author = author,
                        ViewCount = 0,
                        ThumbnailUrl = link.GetValueOrDefault("thumbnail", ""),
                        VideoUrl = href
                    };

                    if (!videos.Any(v => v.VideoId == video.VideoId))
                    {
                        videos.Add(video);
                    }
                }
            }
            catch (Exception ex)
            {
                LogMessage?.Invoke(this, $"[TikTok Scraper] ⚠️ Fallback parse error: {ex.Message}");
            }

            return videos;
        }

        /// <summary>
        /// Parse view count từ text (1.2M, 500K, etc.)
        /// </summary>
        private static long ParseViewCount(string text)
        {
            if (string.IsNullOrEmpty(text)) return 0;

            // Clean text
            text = Regex.Replace(text, @"[^\d.KMBkmb]", "").Trim();
            if (string.IsNullOrEmpty(text)) return 0;

            double multiplier = 1;
            if (text.EndsWith("K", StringComparison.OrdinalIgnoreCase))
            {
                multiplier = 1000;
                text = text[..^1];
            }
            else if (text.EndsWith("M", StringComparison.OrdinalIgnoreCase))
            {
                multiplier = 1000000;
                text = text[..^1];
            }
            else if (text.EndsWith("B", StringComparison.OrdinalIgnoreCase))
            {
                multiplier = 1000000000;
                text = text[..^1];
            }

            if (double.TryParse(text, out var value))
            {
                return (long)(value * multiplier);
            }

            return 0;
        }

        /// <summary>
        /// Extract username từ URL
        /// </summary>
        private static string ExtractUsername(string? url)
        {
            if (string.IsNullOrEmpty(url)) return "unknown";
            
            var match = Regex.Match(url, @"/@([^/?]+)");
            return match.Success ? match.Groups[1].Value : "unknown";
        }

        /// <summary>
        /// Clean text
        /// </summary>
        private static string CleanText(string? text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            return Regex.Replace(text, @"\s+", " ").Trim();
        }

        public async ValueTask DisposeAsync()
        {
            if (_browser != null)
            {
                await _browser.CloseAsync();
                _browser = null;
            }
            
            _playwright?.Dispose();
            _playwright = null;
            _isInitialized = false;
        }
    }

    /// <summary>
    /// TikTok Video model
    /// </summary>
    public class TikTokVideo
    {
        public string VideoId { get; set; } = "";
        public string Title { get; set; } = "";
        public string Author { get; set; } = "";
        public long ViewCount { get; set; }
        public long LikeCount { get; set; }
        public TimeSpan Duration { get; set; }
        public string ThumbnailUrl { get; set; } = "";
        public string VideoUrl { get; set; } = "";
    }
}
