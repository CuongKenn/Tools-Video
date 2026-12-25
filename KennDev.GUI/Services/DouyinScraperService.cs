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
    /// 🎯 Douyin Scraper - Sử dụng Playwright để scrape Douyin search
    /// ✅ Douyin KHÔNG cần VPN, có thể truy cập trực tiếp
    /// ⚠️ Có thể xuất hiện CAPTCHA slider - video vẫn load được
    /// </summary>
    public class DouyinScraperService : IAsyncDisposable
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
                
                _browser = await _playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
                {
                    Channel = OperatingSystem.IsMacOS() ? "chrome" : null,
                    Headless = true,
                    ChromiumSandbox = OperatingSystem.IsMacOS(),
                    Args = OperatingSystem.IsMacOS() ? new[] { "--lang=zh-CN" } : new[]
                    {
                        "--disable-blink-features=AutomationControlled",
                        "--disable-infobars",
                        "--no-sandbox",
                        "--lang=zh-CN"
                    }
                });

                _isInitialized = true;
                // Log removed - không hiện chi tiết kỹ thuật
            }
            catch (Exception ex)
            {
                LogMessage?.Invoke(this, $"[Douyin Scraper] ❌ Lỗi khởi tạo: {ex.Message}");
                throw;
            }
            finally
            {
                _initLock.Release();
            }
        }

        /// <summary>
        /// 🔍 Tìm kiếm video Douyin theo keyword
        /// </summary>
        public async Task<List<DouyinVideo>> SearchVideosAsync(string keyword, int maxResults = 20, CancellationToken cancellationToken = default)
        {
            var videos = new List<DouyinVideo>();

            try
            {
                await EnsureInitializedAsync();
                if (_browser == null) return videos;

                LogMessage?.Invoke(this, $"[Douyin Scraper] 🔍 Đang tìm kiếm: \"{keyword}\"...");

                var context = await _browser.NewContextAsync(new BrowserNewContextOptions
                {
                    UserAgent = OperatingSystem.IsMacOS() ? null : "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36",
                    ViewportSize = new ViewportSize { Width = 1920, Height = 1080 },
                    Locale = "zh-CN",
                    TimezoneId = "Asia/Shanghai"
                });

                var page = await context.NewPageAsync();

                try
                {
                    // Douyin search URL format: /search/{keyword}
                    var searchUrl = $"https://www.douyin.com/search/{Uri.EscapeDataString(keyword)}";
                    LogMessage?.Invoke(this, $"[Douyin Scraper] 🔄 Đang mở: {searchUrl}");
                    
                    await page.GotoAsync(searchUrl, new PageGotoOptions
                    {
                        WaitUntil = WaitUntilState.DOMContentLoaded,
                        Timeout = 30000
                    });

                    // Đợi page load content
                    await page.WaitForTimeoutAsync(4000);

                    // Scroll để load thêm video
                    LogMessage?.Invoke(this, "[Douyin Scraper] 🔄 Đang scroll để load thêm video...");
                    for (int i = 0; i < 3; i++)
                    {
                        await page.EvaluateAsync("window.scrollBy(0, window.innerHeight)");
                        await page.WaitForTimeoutAsync(1500);
                        if (cancellationToken.IsCancellationRequested) break;
                    }

                    // Extract video data sử dụng JavaScript
                    LogMessage?.Invoke(this, "[Douyin Scraper] 🔄 Đang extract video data...");
                    
                    var videoData = await page.EvaluateAsync<List<Dictionary<string, object?>>?>("""
                        () => {
                            const results = [];
                            
                            // Douyin hiển thị video trong các card với cursor=pointer
                            // Mỗi card có: img (thumbnail), duration, view count, title, author
                            const allElements = document.querySelectorAll('*');
                            const processedIds = new Set();
                            
                            allElements.forEach(el => {
                                // Tìm link đến video
                                const videoLink = el.querySelector('a[href*="/video/"]') || 
                                                  (el.tagName === 'A' && el.href && el.href.includes('/video/') ? el : null);
                                if (!videoLink) return;
                                
                                const href = videoLink.href || videoLink.getAttribute('href');
                                if (!href) return;
                                
                                const videoIdMatch = href.match(/\/video\/(\d+)/);
                                if (!videoIdMatch) return;
                                
                                const videoId = videoIdMatch[1];
                                if (processedIds.has(videoId)) return;
                                
                                // Tìm parent container chứa tất cả info
                                let container = videoLink.closest('li, div[class*="card"], div[class*="Card"]') || videoLink.parentElement;
                                if (!container || container.textContent.length > 1000) {
                                    container = videoLink;
                                }
                                
                                // Extract title từ text content
                                let title = '';
                                const titleEl = container.querySelector('[class*="title"], [class*="desc"], p');
                                if (titleEl) {
                                    title = titleEl.textContent.trim();
                                }
                                if (!title || title.length < 3) {
                                    // Tìm text dài nhất trong container
                                    const texts = container.textContent.split('\n').map(t => t.trim()).filter(t => t.length > 5);
                                    title = texts.find(t => t.includes('#') || t.length > 10) || texts[0] || '';
                                }
                                
                                // Extract author (format: @username hoặc chỉ username)
                                let author = 'unknown';
                                const authorEl = container.querySelector('[class*="author"], [class*="nickname"], a[href*="/@"]');
                                if (authorEl) {
                                    author = authorEl.textContent.trim().replace('@', '');
                                }
                                
                                // Extract view count (format: 2.6万, 52.2万, 1228)
                                let viewCount = 0;
                                const text = container.textContent;
                                const viewMatches = text.match(/(\d+\.?\d*)(万|亿|K|M)?/g) || [];
                                for (const match of viewMatches) {
                                    const numMatch = match.match(/(\d+\.?\d*)(万|亿|K|M)?/);
                                    if (numMatch) {
                                        let num = parseFloat(numMatch[1]);
                                        const suffix = numMatch[2];
                                        if (suffix === '万') num *= 10000;
                                        else if (suffix === '亿') num *= 100000000;
                                        else if (suffix === 'K') num *= 1000;
                                        else if (suffix === 'M') num *= 1000000;
                                        if (num > viewCount && num < 10000000000) viewCount = num;
                                    }
                                }
                                
                                // Extract duration (format: 00:12, 01:08)
                                let durationSec = 0;
                                const durationMatch = text.match(/(\d{1,2}):(\d{2})/);
                                if (durationMatch) {
                                    durationSec = parseInt(durationMatch[1]) * 60 + parseInt(durationMatch[2]);
                                }
                                
                                // Get thumbnail
                                const img = container.querySelector('img');
                                const thumbnail = img ? (img.src || img.getAttribute('data-src') || '') : '';
                                
                                processedIds.add(videoId);
                                results.push({
                                    videoId: videoId,
                                    title: title.substring(0, 300),
                                    author: author.substring(0, 100),
                                    viewCount: Math.floor(viewCount),
                                    durationSec: durationSec,
                                    thumbnail: thumbnail,
                                    url: href.startsWith('http') ? href : 'https://www.douyin.com' + href
                                });
                            });
                            
                            return results;
                        }
                    """);

                    if (videoData != null)
                    {
                        LogMessage?.Invoke(this, $"[Douyin Scraper] 📦 Tìm thấy {videoData.Count} video");

                        foreach (var data in videoData.Take(maxResults))
                        {
                            try
                            {
                                var video = new DouyinVideo
                                {
                                    VideoId = data["videoId"]?.ToString() ?? "",
                                    Title = data["title"]?.ToString() ?? "",
                                    Author = data["author"]?.ToString() ?? "unknown",
                                    ViewCount = Convert.ToInt64(data["viewCount"] ?? 0),
                                    Duration = TimeSpan.FromSeconds(Convert.ToDouble(data["durationSec"] ?? 0)),
                                    ThumbnailUrl = data["thumbnail"]?.ToString() ?? "",
                                    VideoUrl = data["url"]?.ToString() ?? ""
                                };

                                if (!string.IsNullOrEmpty(video.VideoId) && !videos.Any(v => v.VideoId == video.VideoId))
                                {
                                    videos.Add(video);
                                }
                            }
                            catch { }
                        }
                    }

                    LogMessage?.Invoke(this, $"[Douyin Scraper] ✓ Tổng cộng {videos.Count} video");
                }
                finally
                {
                    await page.CloseAsync();
                    await context.CloseAsync();
                }
            }
            catch (PlaywrightException ex)
            {
                LogMessage?.Invoke(this, $"[Douyin Scraper] ❌ Lỗi: {ex.Message}");
                
                if (ex.Message.Contains("Executable doesn't exist"))
                {
                    LogMessage?.Invoke(this, "[Douyin Scraper] 💡 Vui lòng cài đặt lại ứng dụng");
                }
            }
            catch (Exception ex)
            {
                LogMessage?.Invoke(this, $"[Douyin Scraper] ❌ Lỗi: {ex.Message}");
            }

            return videos;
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

    public class DouyinVideo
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
