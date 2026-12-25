using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using KennDev.Core;
using KennDev.Core.Entity;
using KennDev.Core.Util;
using KennDev.VideoTools.Models;
using KennDev.VideoTools.Util;
using static KennDev.Core.Entity.Entity;
using static KennDev.Core.Logger;
using static KennDev.Core.Util.HTTPUtil;

namespace KennDev.VideoTools.Services
{
    /// <summary>
    /// Service để tải video từ Bilibili sử dụng code từ KennDev.Core
    /// Không cần phụ thuộc vào CLI hay BBDown.exe
    /// </summary>
    public class BilibiliDownloadService
    {
        public event EventHandler<string>? LogMessage;
        public event EventHandler<double>? ProgressChanged;
        public event EventHandler<Exception>? PageFailed;
        public event EventHandler<int>? EpisodeStarted; // Thông báo khi bắt đầu tải tập mới

        public BilibiliDownloadService()
        {
            LogMessage?.Invoke(this, "[✓] Bilibili Download Service đã khởi tạo");
        }

        /// <summary>
        /// Parse AV ID từ URL hoặc input
        /// </summary>
        private async Task<string> GetAvIdAsync(string input)
        {
            var avid = input;
            if (input.StartsWith("http"))
            {
                if (input.Contains("b23.tv"))
                {
                    string tmp = await GetWebLocationAsync(input);
                    if (tmp == input) throw new Exception("Chuyển hướng vô hạn");
                    input = tmp;
                }
                if (input.Contains("video/av"))
                {
                    avid = Regex.Match(input, @"av(\d+)").Groups[1].Value;
                }
                else if (input.ToLower().Contains("video/bv"))
                {
                    var bv = Regex.Match(input, @"BV1(\w+)", RegexOptions.IgnoreCase).Groups[1].Value;
                    avid = BilibiliBvConverter.Decode(bv).ToString();
                }
                else if (input.Contains("/ep"))
                {
                    string epId = Regex.Match(input, @"ep(\d+)").Groups[1].Value;
                    avid = $"ep:{epId}";
                }
                else if (input.Contains("/ss"))
                {
                    string ssId = Regex.Match(input, @"ss(\d+)").Groups[1].Value;
                    string epId = await GetEpIdByBangumiSSIdAsync(ssId);
                    avid = $"ep:{epId}";
                }
            }
            else if (input.ToLower().StartsWith("bv"))
            {
                // BV1vfzfBsEpR -> vfzfBsEpR (bỏ "BV1")
                avid = BilibiliBvConverter.Decode(input[3..]).ToString();
            }
            else if (input.ToLower().StartsWith("av"))
            {
                avid = input.ToLower()[2..];
            }
            else if (input.StartsWith("ep"))
            {
                avid = $"ep:{input[2..]}";
            }
            return avid;
        }

        private async Task<string> GetEpIdByBangumiSSIdAsync(string ssId)
        {
            string api = $"https://api.bilibili.com/pgc/view/web/season?season_id={ssId}";
            string json = await GetWebSourceAsync(api);
            using var jDoc = JsonDocument.Parse(json);
            string epId = jDoc.RootElement.GetProperty("result").GetProperty("episodes").EnumerateArray().First().GetProperty("id").ToString();
            return epId;
        }

        /// <summary>
        /// Lấy thông tin video từ URL Bilibili
        /// </summary>
        public Task<BilibiliVideoInfo> GetVideoInfoAsync(string url) => GetVideoInfoAsync(url, false);

        public async Task<BilibiliVideoInfo> GetVideoInfoAsync(string url, bool useIntlApi)
        {
            try
            {
                LogMessage?.Invoke(this, $"[Info] Đang phân tích URL: {url}");
                
                // Parse URL để lấy ID
                string id = await GetAvIdAsync(url);
                LogMessage?.Invoke(this, $"[Info] ID: {id}");

                // Fetch video info
                var fetcher = FetcherFactory.CreateFetcher(id, useIntlApi);
                var vInfo = await fetcher.FetchAsync(id);

                // Convert sang BilibiliVideoInfo
                var videoInfo = new BilibiliVideoInfo
                {
                    Title = vInfo.Title,
                    Description = vInfo.Desc,
                    Author = vInfo.PagesInfo.FirstOrDefault()?.ownerName ?? "Unknown",
                    PublishDate = DateTimeOffset.FromUnixTimeSeconds(vInfo.PubTime).DateTime,
                    Duration = TimeSpan.FromSeconds(vInfo.PagesInfo.Sum(p => p.dur)),
                    ThumbnailUrl = vInfo.Pic,
                    PageCount = vInfo.PagesInfo.Count
                };

                LogMessage?.Invoke(this, $"[✓] Đã lấy thông tin: {videoInfo.Title}");
                return videoInfo;
            }
            catch (Exception ex)
            {
                LogMessage?.Invoke(this, $"[Lỗi] {ex.Message}");
                throw;
            }
        }

        /// <summary>
        /// Lấy số lượng tập của video từ URL (dùng để đếm tổng số video)
        /// </summary>
        public async Task<int> GetPageCountAsync(string url)
        {
            try
            {
                string id = await GetAvIdAsync(url);
                var fetcher = FetcherFactory.CreateFetcher(id, false);
                var vInfo = await fetcher.FetchAsync(id);
                return vInfo.PagesInfo.Count;
            }
            catch (Exception ex)
            {
                LogMessage?.Invoke(this, $"[Lỗi] Không lấy được số tập từ {url}: {ex.Message}");
                return 1; // Default về 1 nếu lỗi
            }
        }

        /// <summary>
        /// Tải video xuống
        /// </summary>
        public async Task DownloadAsync(string url, string savePath, BilibiliDownloadOptions options, CancellationToken cancellationToken = default)
        {
            try
            {
                LogMessage?.Invoke(this, $"[Download] Bắt đầu tải: {url}");
                
                // Parse URL
                string id = await GetAvIdAsync(url);
                
                // Phase 1: Apply Cookie/AccessToken if provided
                if (!string.IsNullOrEmpty(options.Cookie))
                {
                    KennDev.Core.Config.COOKIE = options.Cookie;
                    LogMessage?.Invoke(this, "[Auth] Đã áp dụng Cookie");
                }
                if (!string.IsNullOrEmpty(options.AccessToken))
                {
                    KennDev.Core.Config.TOKEN = options.AccessToken;
                    LogMessage?.Invoke(this, "[Auth] Đã áp dụng Access Token");
                }

                // Phase 1: Use International API if requested
                bool useIntlApi = options.UseIntlApi;
                var fetcher = FetcherFactory.CreateFetcher(id, useIntlApi);
                var vInfo = await fetcher.FetchAsync(id);

                LogMessage?.Invoke(this, $"[Info] Tiêu đề: {vInfo.Title}");
                LogMessage?.Invoke(this, $"[Info] Số phần: {vInfo.PagesInfo.Count}");

                // Phase 1: Only Show Info Mode
                if (options.OnlyShowInfo)
                {
                    LogMessage?.Invoke(this, "[Mode] Chế độ chỉ xem thông tin - không tải xuống");
                    LogMessage?.Invoke(this, $"[Info] Mô tả: {vInfo.Desc}");
                    foreach (var page in vInfo.PagesInfo)
                    {
                        LogMessage?.Invoke(this, $"  [P{page.index}] {page.title} (cid: {page.cid})");
                    }
                    LogMessage?.Invoke(this, "[✓] Hoàn tất phân tích!");
                    return;
                }

                // Tạo thư mục nếu chưa có
                if (!Directory.Exists(savePath))
                {
                    Directory.CreateDirectory(savePath);
                }

                // Phase 1: Parse page selection
                var selectedPages = ParsePageSelection(options.SelectPage, vInfo.PagesInfo.Count);
                if (!string.IsNullOrWhiteSpace(options.SelectPage) && selectedPages.Count == 0)
                    throw new ArgumentException("Không tìm thấy tập đã chọn.");
                var pagesToDownload = selectedPages.Any() 
                    ? vInfo.PagesInfo.Where((p, idx) => selectedPages.Contains(idx)).ToList()
                    : vInfo.PagesInfo;

                if (selectedPages.Any())
                {
                    LogMessage?.Invoke(this, $"[Select] Đã chọn {pagesToDownload.Count} phần: {string.Join(", ", selectedPages.Select(i => i + 1))}");
                }

                // Download từng phần
                int totalPages = pagesToDownload.Count;
                for (int i = 0; i < totalPages; i++)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        LogMessage?.Invoke(this, "[✗] Đã hủy tải xuống");
                        break;
                    }

                    var page = pagesToDownload[i];
                    
                    // Thông báo bắt đầu tập mới (để MainWindow cập nhật counter)
                    EpisodeStarted?.Invoke(this, i + 1);
                    
                    LogMessage?.Invoke(this, $"[{i + 1}/{totalPages}] Đang tải: {page.title}");

                    try
                    {
                        // Parse video để lấy URLs
                        string encoding = options.VideoCodec ?? "hevc";
                        var parseResult = await Parser.ExtractTracksAsync(id, page.aid, page.cid, page.epid, false, useIntlApi, false, encoding);

                        // Download page
                        await DownloadPageAsync(parseResult, savePath, vInfo.Title, page, options, cancellationToken);

                        // Download subtitles (default, unless skipped or in subtitle-only mode)
                        if (!options.SkipSubtitle && !options.SubtitleOnly)
                        {
                            LogMessage?.Invoke(this, $"[Phụ đề] Đang tải phụ đề cho phần {page.index}...");
                            await DownloadSubtitlesAsync(page.aid, page.cid, page.epid, page.index, savePath, cancellationToken);
                        }
                        else if (options.SkipSubtitle)
                        {
                            LogMessage?.Invoke(this, $"[Phụ đề] ⏭️ Đã bỏ qua phụ đề (theo cài đặt)");
                        }

                        double progress = (double)(i + 1) / totalPages * 100;
                        ProgressChanged?.Invoke(this, progress);
                    }
                    catch (Exception ex)
                    {
                        PageFailed?.Invoke(this, ex);
                        LogMessage?.Invoke(this, $"[Lỗi phần {i + 1}] {ex.Message}");
                    }
                }

                LogMessage?.Invoke(this, $"[✓] Hoàn thành tải xuống!");
            }
            catch (Exception ex)
            {
                LogMessage?.Invoke(this, $"[Lỗi] {ex.Message}");
                throw;
            }
        }

        /// <summary>
        /// Parse page selection string: "1,2,3" or "3-5" or "ALL"
        /// Returns 0-based indices
        /// </summary>
        private List<int> ParsePageSelection(string? selection, int totalPages)
        {
            var result = new List<int>();
            if (string.IsNullOrWhiteSpace(selection))
                return result; // Empty = all pages

            selection = selection.ToUpper().Trim();
            
            if (selection == "ALL")
                return Enumerable.Range(0, totalPages).ToList();

            var parts = selection.Split(',');
            foreach (var part in parts)
            {
                var trimmed = part.Trim();
                
                if (trimmed.Contains('-'))
                {
                    // Range: "3-5"
                    var range = trimmed.Split('-');
                    if (range.Length == 2 && int.TryParse(range[0], out int start) && int.TryParse(range[1], out int end))
                    {
                        for (int i = Math.Max(start, 1); i <= Math.Min(end, totalPages); i++)
                        {
                            int index = i - 1; // Convert to 0-based
                            if (index >= 0 && index < totalPages && !result.Contains(index))
                                result.Add(index);
                        }
                    }
                }
                else if (int.TryParse(trimmed, out int pageNum))
                {
                    // Single page: "1", "2", "3"
                    int index = pageNum - 1; // Convert to 0-based
                    if (index >= 0 && index < totalPages && !result.Contains(index))
                        result.Add(index);
                }
                else if (trimmed == "LAST" || trimmed == "LATEST")
                {
                    int index = totalPages - 1;
                    if (!result.Contains(index))
                        result.Add(index);
                }
            }

            result.Sort();
            return result;
        }

        private async Task DownloadPageAsync(ParsedResult parseResult, string savePath, string videoTitle, Page page, BilibiliDownloadOptions options, CancellationToken cancellationToken)
        {
            // Phase 1: Handle special download modes
            if (options.SubtitleOnly)
            {
                await DownloadSubtitlesAsync(page.aid, page.cid, page.epid, page.index, savePath, cancellationToken);
                return;
            }

            if (options.CoverOnly)
            {
                // TODO: Implement cover download
                LogMessage?.Invoke(this, "  [⚠️] CoverOnly mode chưa được implement");
                return;
            }

            if (options.DanmakuOnly)
            {
                // TODO: Implement danmaku download
                LogMessage?.Invoke(this, "  [⚠️] DanmakuOnly mode chưa được implement");
                return;
            }

            // Sanitize filename
            string safeTitle;
            if (!string.IsNullOrWhiteSpace(options.CustomFileName))
            {
                // Sử dụng tên tùy chỉnh
                safeTitle = SanitizeFileName(options.CustomFileName);
                
                // Nếu có nhiều video, thêm index video
                if (options.TotalVideos > 1)
                {
                    safeTitle = SanitizeFileName($"{options.CustomFileName}-{options.VideoIndex}");
                }
                
                // Nếu có nhiều phần, thêm index phần
                if (page.index > 1 || !string.IsNullOrEmpty(page.title))
                {
                    safeTitle = SanitizeFileName($"{safeTitle} - P{page.index}");
                }
            }
            else
            {
                // Sử dụng tên gốc
                safeTitle = SanitizeFileName($"{videoTitle} - P{page.index} {page.title}");
            }
            string outputPath = Path.Combine(savePath, $"{safeTitle}.mp4");

            try
            {
                // Tạo thư mục tạm cho page
                string tempDir = Path.Combine(savePath, page.aid);
                if (!Directory.Exists(tempDir))
                    Directory.CreateDirectory(tempDir);

                string videoPath = "";
                string audioPath = "";

                // Phase 1: VideoOnly mode - only download video, skip audio
                bool downloadVideo = !options.AudioOnly;
                bool downloadAudio = !options.VideoOnly;

                // Lấy video track theo quality
                Video? selectedVideo = null;
                if (downloadVideo && parseResult.VideoTracks.Any())
                {
                    if (options.Quality > 0)
                    {
                        // Tìm theo quality ID cụ thể
                        selectedVideo = parseResult.VideoTracks
                            .Where(v => int.TryParse(v.id, out int vid) && vid == options.Quality)
                            .OrderByDescending(v => v.bandwith)
                            .FirstOrDefault();
                        
                        // Nếu không tìm thấy quality đã chọn, fallback về quality thấp hơn gần nhất
                        if (selectedVideo == null)
                        {
                            selectedVideo = parseResult.VideoTracks
                                .Where(v => int.TryParse(v.id, out int vid) && vid <= options.Quality)
                                .OrderByDescending(v => int.TryParse(v.id, out int vid) ? vid : 0)
                                .ThenByDescending(v => v.bandwith)
                                .FirstOrDefault();
                        }
                        
                        // Nếu vẫn không có, lấy tốt nhất
                        if (selectedVideo == null)
                        {
                            selectedVideo = parseResult.VideoTracks
                                .OrderByDescending(v => v.bandwith)
                                .FirstOrDefault();
                        }
                        
                        LogMessage?.Invoke(this, $"  [Chất lượng] Đã chọn: {selectedVideo?.dfn ?? "N/A"}");
                    }
                    else
                    {
                        // Quality = 0: lấy tốt nhất
                        selectedVideo = parseResult.VideoTracks
                            .OrderByDescending(v => v.bandwith)
                            .FirstOrDefault();
                    }
                }

                // Lấy audio track tốt nhất
                Audio? selectedAudio = null;
                if (downloadAudio && parseResult.AudioTracks.Any())
                {
                    selectedAudio = parseResult.AudioTracks
                        .OrderByDescending(a => a.bandwith)
                        .FirstOrDefault();
                }

                // Download video
                if (selectedVideo != null && downloadVideo)
                {
                    videoPath = Path.Combine(tempDir, $"{page.aid}.{page.cid}.P{page.index}.mp4.m4s");
                    LogMessage?.Invoke(this, $"  [Video] {selectedVideo.dfn} - {selectedVideo.codecs}");
                    await DownloadFileAsync(selectedVideo.baseUrl, videoPath, "Video", cancellationToken);
                }

                // Download audio
                if (selectedAudio != null && downloadAudio)
                {
                    audioPath = Path.Combine(tempDir, $"{page.aid}.{page.cid}.P{page.index}.m4a.m4s");
                    LogMessage?.Invoke(this, $"  [Audio] {selectedAudio.codecs} - {selectedAudio.bandwith} kbps");
                    await DownloadFileAsync(selectedAudio.baseUrl, audioPath, "Audio", cancellationToken);
                }

                // Phase 1: Handle VideoOnly/AudioOnly modes - keep files separate
                if (options.VideoOnly && !string.IsNullOrEmpty(videoPath))
                {
                    string videoOutput = Path.Combine(savePath, $"{safeTitle}_video.mp4");
                    File.Move(videoPath, videoOutput, true);
                    LogMessage?.Invoke(this, $"  [✓] Đã lưu video: {Path.GetFileName(videoOutput)}");
                    outputPath = videoOutput;
                }
                else if (options.AudioOnly && !string.IsNullOrEmpty(audioPath))
                {
                    string audioOutput = Path.Combine(savePath, $"{safeTitle}_audio.m4a");
                    File.Move(audioPath, audioOutput, true);
                    LogMessage?.Invoke(this, $"  [✓] Đã lưu audio: {Path.GetFileName(audioOutput)}");
                    outputPath = audioOutput;
                }
                // Mux video và audio nếu có cả hai
                else if (!string.IsNullOrEmpty(videoPath) && !string.IsNullOrEmpty(audioPath) && !options.SkipMux)
                {
                    LogMessage?.Invoke(this, $"  [Mux] Đang ghép video và audio...");
                    await MuxVideoAudioAsync(videoPath, audioPath, outputPath, cancellationToken);
                    
                    // Cleanup temp files
                    if (File.Exists(videoPath)) File.Delete(videoPath);
                    if (File.Exists(audioPath)) File.Delete(audioPath);
                }
                else if (!string.IsNullOrEmpty(videoPath))
                {
                    // Chỉ có video
                    File.Move(videoPath, outputPath, true);
                }
                else if (!string.IsNullOrEmpty(audioPath))
                {
                    // Chỉ có audio
                    var audioOutput = Path.ChangeExtension(outputPath, ".m4a");
                    File.Move(audioPath, audioOutput, true);
                    outputPath = audioOutput;
                }


                // Cleanup temp directory
                if (Directory.Exists(tempDir) && Directory.GetFiles(tempDir).Length == 0)
                {
                    Directory.Delete(tempDir, true);
                }

                LogMessage?.Invoke(this, $"  [✓] Đã lưu: {Path.GetFileName(outputPath)}");
            }
            catch (Exception ex)
            {
                LogMessage?.Invoke(this, $"  [Lỗi] {ex.Message}");
                throw;
            }
        }

        private async Task DownloadFileAsync(string url, string filePath, string fileType, CancellationToken cancellationToken)
        {
            using var client = new System.Net.Http.HttpClient();
            client.Timeout = TimeSpan.FromMinutes(30);
            client.DefaultRequestHeaders.Add("Referer", "https://www.bilibili.com");
            client.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0");
            var host = new Uri(url).Host;
            if (!string.IsNullOrEmpty(Config.COOKIE) &&
                (host.EndsWith(".bilibili.com", StringComparison.OrdinalIgnoreCase) ||
                 host.EndsWith(".bilibili.tv", StringComparison.OrdinalIgnoreCase)))
                client.DefaultRequestHeaders.Add("Cookie", Config.COOKIE);

            using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            response.EnsureSuccessStatusCode();

            long? totalBytes = response.Content.Headers.ContentLength;
            using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var fileStream = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.None);
            
            var buffer = new byte[8192];
            long totalRead = 0;
            int bytesRead;
            var lastProgressReport = DateTime.MinValue;

            while ((bytesRead = await stream.ReadAsync(buffer, 0, buffer.Length, cancellationToken)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                
                await fileStream.WriteAsync(buffer, 0, bytesRead, cancellationToken);
                totalRead += bytesRead;

                if (totalBytes.HasValue && totalBytes > 0)
                {
                    double progress = (double)totalRead / totalBytes.Value * 100;
                    
                    // Report progress every 0.5 second to avoid UI spam
                    var now = DateTime.Now;
                    if ((now - lastProgressReport).TotalMilliseconds > 500)
                    {
                        ProgressChanged?.Invoke(this, progress);
                        LogMessage?.Invoke(this, $"    [{fileType}] {FormatFileSize(totalRead)} / {FormatFileSize(totalBytes.Value)} ({progress:F1}%)");
                        lastProgressReport = now;
                    }
                }
            }
            
            // Report 100% when complete
            if (totalBytes.HasValue && totalBytes > 0)
            {
                ProgressChanged?.Invoke(this, 100);
            }
        }

        private async Task MuxVideoAudioAsync(string videoPath, string audioPath, string outputPath, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            
            // Tìm ffmpeg
            string ffmpegPath = FindFFmpeg();
            if (string.IsNullOrEmpty(ffmpegPath))
            {
                LogMessage?.Invoke(this, "  [⚠️] Không thể ghép video và audio, giữ file video riêng");
                File.Move(videoPath, outputPath, true);
                return;
            }

            // Note: -sn flag removes embedded subtitles, but Bilibili videos typically don't have embedded subs
            // Subtitles are usually downloaded as separate files which we handle via DownloadSubtitlesAsync
            var startInfo = new System.Diagnostics.ProcessStartInfo
            {
                FileName = ffmpegPath,
                ArgumentList = { "-i", videoPath, "-i", audioPath, "-c", "copy", "-y", outputPath },
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            using var process = System.Diagnostics.Process.Start(startInfo);
            if (process == null)
                throw new Exception("Không thể khởi động ffmpeg");

            // Đọc output để tránh bị block
            var outputTask = process.StandardError.BaseStream.CopyToAsync(Stream.Null, cancellationToken);

            try
            {
                await process.WaitForExitAsync(cancellationToken);
                await outputTask;
            }
            catch (OperationCanceledException)
            {
                // Kill FFmpeg process khi cancel
                if (!process.HasExited)
                {
                    process.Kill(true);
                    LogMessage?.Invoke(this, "  [✗] Đã hủy xử lý video");
                }
                throw;
            }

            if (process.ExitCode != 0)
            {
                PageFailed?.Invoke(this, new InvalidOperationException("FFmpeg không ghép được âm thanh."));
                LogMessage?.Invoke(this, "  [⚠️] Không thể ghép video và audio, giữ file video riêng");
                File.Move(videoPath, outputPath, true);
            }
        }

        private string FindFFmpeg()
        {
            // Ưu tiên dùng từ ToolsManager
            if (File.Exists(ToolsManager.FFmpegPath))
                return ToolsManager.FFmpegPath;

            // Fallback: tìm trong các đường dẫn khác
            string[] possiblePaths =
            {
                "ffmpeg.exe",
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ffmpeg", "ffmpeg.exe"),
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ffmpeg.exe"),
                @"C:\ProgramData\chocolatey\bin\ffmpeg.exe",
                @"C:\ffmpeg\bin\ffmpeg.exe",
            };

            foreach (var path in possiblePaths)
            {
                if (File.Exists(path))
                    return Path.GetFullPath(path);
            }

            // Tìm trong PATH
            try
            {
                var process = new System.Diagnostics.Process
                {
                    StartInfo = new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = "where",
                        Arguments = "ffmpeg",
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        CreateNoWindow = true
                    }
                };
                process.Start();
                string output = process.StandardOutput.ReadLine() ?? "";
                process.WaitForExit();
                if (File.Exists(output))
                    return output;
            }
            catch { }

            return string.Empty;
        }

        private string FormatFileSize(long fileSize)
        {
            return fileSize switch
            {
                >= 1024 * 1024 * 1024 => $"{fileSize / (1024.0 * 1024 * 1024):F2} GB",
                >= 1024 * 1024 => $"{fileSize / (1024.0 * 1024):F2} MB",
                >= 1024 => $"{fileSize / 1024.0:F2} KB",
                _ => $"{fileSize} B"
            };
        }

        private async Task DownloadSubtitlesAsync(string aid, string cid, string epId, int index, string outputDir, CancellationToken cancellationToken)
        {
            // Detect international or normal Bilibili
            bool isIntl = !string.IsNullOrEmpty(epId);
            
            var subtitles = await SubUtil.GetSubtitlesAsync(aid, cid, epId, index, isIntl);
            
            if (subtitles == null || subtitles.Count == 0)
            {
                LogMessage?.Invoke(this, "  [📝] Không có phụ đề");
                return;
            }

            LogMessage?.Invoke(this, $"  [📝] Tìm thấy {subtitles.Count} phụ đề");
            
            foreach (var subtitle in subtitles)
            {
                try
                {
                    var (code, name) = SubUtil.GetSubtitleCode(subtitle.lan);
                    string fileName = $"{aid}.{cid}.{subtitle.lan}.srt";
                    string subtitlePath = Path.Combine(outputDir, fileName);
                    
                    LogMessage?.Invoke(this, $"    [{subtitle.lan}] {name}");
                    
                    // Download subtitle JSON
                    string subtitleUrl = subtitle.url;
                    if (!subtitleUrl.StartsWith("http"))
                    {
                        subtitleUrl = "https:" + subtitleUrl;
                    }
                    
                    string json = await GetWebSourceAsync(subtitleUrl);
                    
                    // Convert JSON to SRT format
                    string srt = ConvertJsonToSrt(json);
                    
                    // Save to file
                    await File.WriteAllTextAsync(subtitlePath, srt, Encoding.UTF8, cancellationToken);
                    
                    LogMessage?.Invoke(this, $"    [✓] Đã lưu: {fileName}");
                }
                catch (Exception ex)
                {
                    LogMessage?.Invoke(this, $"    [✗] Lỗi: {subtitle.lan} - {ex.Message}");
                }
            }
        }

        private string ConvertJsonToSrt(string json)
        {
            var sb = new StringBuilder();
            int index = 1;
            
            using var doc = JsonDocument.Parse(json);
            var body = doc.RootElement.GetProperty("body");
            
            foreach (var item in body.EnumerateArray())
            {
                double from = item.GetProperty("from").GetDouble();
                double to = item.GetProperty("to").GetDouble();
                string content = item.GetProperty("content").GetString() ?? "";
                
                sb.AppendLine(index.ToString());
                sb.AppendLine($"{FormatTime(from)} --> {FormatTime(to)}");
                sb.AppendLine(content);
                sb.AppendLine();
                
                index++;
            }
            
            return sb.ToString();
        }

        private string FormatTime(double seconds)
        {
            var ts = TimeSpan.FromSeconds(seconds);
            return $"{ts.Hours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2},{ts.Milliseconds:D3}";
        }

        private string SanitizeFileName(string fileName)
        {
            var invalid = Path.GetInvalidFileNameChars();
            var sanitized = string.Join("_", fileName.Split(invalid, StringSplitOptions.RemoveEmptyEntries));
            return sanitized.Trim().TrimEnd('.');
        }
    }
}
