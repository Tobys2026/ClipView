using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using FFmpeg.AutoGen;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Webp;
using SixLabors.ImageSharp.PixelFormats;
using VideoSorter.Core.Services;

namespace VideoSorter.Media;

// Implements spec §2, §4.1, §4.3 & §7: In-process FFmpeg Media Probe with D3D11VA GPU Acceleration, Single-Pass Extraction, and Deterministic Disposal
public unsafe class FFmpegMediaProbe : IMediaProbe, IExtendedMediaProbe
{
    private readonly MediaCacheManager _cacheManager;

    // One D3D11VA device for the whole process. Creating one per file spins up and tears down a
    // full D3D11 device + video context per probe, which on a large library costs more than the
    // decode it accelerates. FFmpeg's d3d11va hwcontext enables ID3D11Multithread protection, so a
    // single device is safe to share across the 2-4 concurrent probe threads (spec §7).
    [UnmanagedCallersOnly(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
    private static int InterruptCallback(void* opaque)
    {
        if (opaque == null) return 0;
        try
        {
            var handle = GCHandle.FromIntPtr((IntPtr)opaque);
            if (!handle.IsAllocated) return 0;
            long startTicks = (long)handle.Target!;
            long elapsed = Environment.TickCount64 - startTicks;
            const long TimeoutMs = 10000; // 10 second timeout for native FFmpeg I/O
            return elapsed > TimeoutMs ? 1 : 0;
        }
        catch
        {
            return 0;
        }
    }

    private static readonly object SharedDeviceLock = new();
    private static IntPtr _sharedD3d11Device;
    private static bool _sharedD3d11DeviceAttempted;

    /// <summary>
    /// When false, AcquireHardwareDeviceRef() returns null, forcing software CPU decoding
    /// for all thumbnail and scrub-strip extraction. Default: true.
    /// </summary>
    public static bool UseHardwareAcceleration { get; set; } = true;

    public FFmpegMediaProbe(MediaCacheManager cacheManager)
    {
        _cacheManager = cacheManager ?? throw new ArgumentNullException(nameof(cacheManager));
        FFmpegInitializer.Initialize();
    }

    // Implements spec §7: Returns a new reference to the process-wide D3D11VA device, or null when
    // hardware decode is unavailable. The failure is cached so an unsupported GPU is probed once,
    // not once per file.
    private static AVBufferRef* AcquireHardwareDeviceRef()
    {
        if (!UseHardwareAcceleration) return null;

        lock (SharedDeviceLock)
        {
            if (!_sharedD3d11DeviceAttempted)
            {
                _sharedD3d11DeviceAttempted = true;

                AVBufferRef* pCreated = null;
                if (ffmpeg.av_hwdevice_ctx_create(&pCreated, AVHWDeviceType.AV_HWDEVICE_TYPE_D3D11VA, null, null, 0) == 0)
                {
                    _sharedD3d11Device = (IntPtr)pCreated;
                }
            }

            if (_sharedD3d11Device == IntPtr.Zero)
            {
                return null;
            }

            return ffmpeg.av_buffer_ref((AVBufferRef*)_sharedD3d11Device);
        }
    }

    // Implements spec §4.1 & §7: Executes single-pass probe extracting duration, resolution, codec, thumbnail and scrub-strip frames
    public Task<MediaProbeResult> ProbeAsync(string filePath, CancellationToken cancellationToken = default)
    {
        return Task.Run(() => ProbeInternal(filePath, cancellationToken), cancellationToken);
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, ExtendedMediaInfo> ExtendedInfoCache = new(StringComparer.OrdinalIgnoreCase);

    // Spec §6 keeps per-file state off the heap library-wide; this was the one cache with no ceiling,
    // gaining an entry for every file ever probed and holding them for the life of the process.
    private const int MaxExtendedInfoCacheEntries = 4096;

    // Implements spec §6: Records one probed container's metadata, dropping the cache wholesale once
    // it exceeds its ceiling. A clear rather than an LRU eviction because these entries are cheap to
    // recompute, there is no access-order tracking to piggyback on, and the bound only needs to hold.
    private static void StoreExtendedInfo(string cacheKey, ExtendedMediaInfo info)
    {
        if (ExtendedInfoCache.Count >= MaxExtendedInfoCacheEntries)
        {
            ExtendedInfoCache.Clear();
        }

        ExtendedInfoCache[cacheKey] = info;
    }

    private static string GetExtendedCacheKey(string filePath)
    {
        try
        {
            var fi = new FileInfo(filePath);
            return $"{filePath.ToLowerInvariant()}|{fi.LastWriteTimeUtc.Ticks}|{fi.Length}";
        }
        catch
        {
            return filePath.ToLowerInvariant();
        }
    }

    // Implements spec §4.2: Reads container-level metadata for the video info dialog with in-memory caching.
    public Task<ExtendedMediaInfo> GetExtendedInfoAsync(string filePath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return Task.FromResult(new ExtendedMediaInfo(ErrorMessage: "File not found"));
        }

        string cacheKey = GetExtendedCacheKey(filePath);
        if (ExtendedInfoCache.TryGetValue(cacheKey, out var cached))
        {
            return Task.FromResult(cached);
        }

        return Task.Run(() =>
        {
            var result = GetExtendedInfoInternal(filePath, cancellationToken);
            if (string.IsNullOrEmpty(result.ErrorMessage))
            {
                StoreExtendedInfo(cacheKey, result);
            }
            return result;
        }, cancellationToken);
    }

    private ExtendedMediaInfo GetExtendedInfoInternal(string filePath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return new ExtendedMediaInfo(ErrorMessage: "File not found");
        }

        AVFormatContext* pFormatContext = null;
        AVDictionary* pOptions = null;
        GCHandle handle = default;

        try
        {
            pFormatContext = ffmpeg.avformat_alloc_context();
            var formatCtx = pFormatContext;

            formatCtx->max_analyze_duration = 150_000; // 150ms fast header probe
            formatCtx->probesize = 500_000; // 500 KB
            formatCtx->flags |= ffmpeg.AVFMT_FLAG_FAST_SEEK | ffmpeg.AVFMT_FLAG_NOBUFFER;

            ffmpeg.av_dict_set(&pOptions, "scan_all_pmts", "0", 0);
            ffmpeg.av_dict_set(&pOptions, "analyzeduration", "150000", 0);
            ffmpeg.av_dict_set(&pOptions, "probesize", "500000", 0);

            // Interrupt guard: a stalled read on a flaky file must not hang the dialog open indefinitely.
            long startTicks = Environment.TickCount64;
            handle = GCHandle.Alloc(startTicks);

            formatCtx->interrupt_callback.callback.Pointer = (IntPtr)(delegate* unmanaged[Cdecl]<void*, int>)&InterruptCallback;
            formatCtx->interrupt_callback.opaque = (void*)GCHandle.ToIntPtr(handle);

            if (ffmpeg.avformat_open_input(&formatCtx, filePath, null, &pOptions) < 0)
            {
                pFormatContext = formatCtx;
                return new ExtendedMediaInfo(ErrorMessage: "Could not read this file's metadata.");
            }

            pFormatContext = formatCtx;

            if (ffmpeg.avformat_find_stream_info(pFormatContext, null) < 0)
            {
                return new ExtendedMediaInfo(ErrorMessage: "Could not read this file's stream information.");
            }

            cancellationToken.ThrowIfCancellationRequested();

            return ExtractExtendedInfoFromContext(pFormatContext);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new ExtendedMediaInfo(ErrorMessage: ex.Message);
        }
        finally
        {
            if (pOptions != null)
            {
                ffmpeg.av_dict_free(&pOptions);
            }
            if (pFormatContext != null)
            {
                pFormatContext->interrupt_callback.callback.Pointer = IntPtr.Zero;
                pFormatContext->interrupt_callback.opaque = null;
                var toClose = pFormatContext;
                ffmpeg.avformat_close_input(&toClose);
            }
            if (handle.IsAllocated)
            {
                handle.Free();
            }
        }
    }

    private static ExtendedMediaInfo ExtractExtendedInfoFromContext(AVFormatContext* pFormatContext)
    {
        long? bitrate = pFormatContext->bit_rate > 0 ? pFormatContext->bit_rate : null;

        string? container = pFormatContext->iformat != null
            ? Marshal.PtrToStringAnsi((IntPtr)pFormatContext->iformat->long_name)
            : null;

        double? frameRate = null;
        string? pixelFormat = null;
        string? audioCodec = null;
        int? audioChannels = null;
        int? audioSampleRate = null;

        for (int i = 0; i < pFormatContext->nb_streams; i++)
        {
            var stream = pFormatContext->streams[i];

            if (stream->codecpar->codec_type == AVMediaType.AVMEDIA_TYPE_VIDEO && frameRate == null)
            {
                double fps = ffmpeg.av_q2d(stream->avg_frame_rate);

                // avg_frame_rate is 0/0 for variable-rate and some streaming containers; r_frame_rate
                // is the usable fallback there.
                if (fps <= 0 || double.IsNaN(fps) || double.IsInfinity(fps))
                {
                    fps = ffmpeg.av_q2d(stream->r_frame_rate);
                }

                if (fps > 0 && !double.IsNaN(fps) && !double.IsInfinity(fps))
                {
                    frameRate = fps;
                }

                pixelFormat = ffmpeg.av_get_pix_fmt_name((AVPixelFormat)stream->codecpar->format);
            }
            else if (stream->codecpar->codec_type == AVMediaType.AVMEDIA_TYPE_AUDIO && audioCodec == null)
            {
                audioCodec = ffmpeg.avcodec_get_name(stream->codecpar->codec_id);
                audioChannels = stream->codecpar->ch_layout.nb_channels;
                audioSampleRate = stream->codecpar->sample_rate > 0 ? stream->codecpar->sample_rate : null;
            }
        }

        DateTime? creationTime = ReadCreationTime(pFormatContext);

        return new ExtendedMediaInfo(
            BitrateBitsPerSecond: bitrate,
            FrameRate: frameRate,
            ContainerFormat: container,
            PixelFormat: pixelFormat,
            CreationTimeUtc: creationTime,
            AudioCodec: audioCodec,
            AudioChannels: audioChannels,
            AudioSampleRateHz: audioSampleRate);
    }

    // Implements spec §4.2: Reads the capture timestamp the recording device embedded in the
    // container, which is the only place a true "date captured" exists - filesystem dates change
    // whenever the file is copied or moved.
    private static DateTime? ReadCreationTime(AVFormatContext* pFormatContext)
    {
        AVDictionaryEntry* entry = ffmpeg.av_dict_get(pFormatContext->metadata, "creation_time", null, 0);
        if (entry == null) return null;

        string? raw = Marshal.PtrToStringAnsi((IntPtr)entry->value);
        if (string.IsNullOrWhiteSpace(raw)) return null;

        return DateTime.TryParse(
            raw,
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal,
            out var parsed)
            ? parsed
            : null;
    }

    private MediaProbeResult ProbeInternal(string filePath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return new MediaProbeResult(null, null, null, null, IsCorrupt: true, ErrorMessage: "File not found");
        }

        var fileInfo = new FileInfo(filePath);
        if (fileInfo.Length == 0) // 0-byte file edge case per spec §7
        {
            return new MediaProbeResult(null, null, null, null, IsCorrupt: true, ErrorMessage: "0-byte file");
        }

        AVFormatContext* pFormatContext = null;
        AVCodecContext* pCodecContext = null;
        AVFrame* pFrame = null;
        AVFrame* pFrameRGB = null;
        AVPacket* pPacket = null;
        SwsContext* pSwsContext = null;
        GCHandle handle = default;

        try
        {
            // 1. Open Input File
            pFormatContext = ffmpeg.avformat_alloc_context();
            var formatCtx = pFormatContext;

            long startTicks = Environment.TickCount64;
            handle = GCHandle.Alloc(startTicks);

            formatCtx->interrupt_callback.callback.Pointer = (IntPtr)(delegate* unmanaged[Cdecl]<void*, int>)&InterruptCallback;
            formatCtx->interrupt_callback.opaque = (void*)GCHandle.ToIntPtr(handle);

            int openResult = ffmpeg.avformat_open_input(&formatCtx, filePath, null, null);
            pFormatContext = formatCtx;

            if (openResult < 0)
            {
                return new MediaProbeResult(null, null, null, null, IsCorrupt: true, ErrorMessage: "Failed to open format context");
            }

            // 2. Read Stream Info
            if (ffmpeg.avformat_find_stream_info(pFormatContext, null) < 0 || pFormatContext->nb_streams == 0)
            {
                return new MediaProbeResult(null, null, null, null, IsCorrupt: true, ErrorMessage: "Failed to find stream info");
            }

            // 3. Find Video Stream
            int videoStreamIndex = -1;
            AVStream* pVideoStream = null;
            for (int i = 0; i < pFormatContext->nb_streams; i++)
            {
                if (pFormatContext->streams[i]->codecpar->codec_type == AVMediaType.AVMEDIA_TYPE_VIDEO)
                {
                    videoStreamIndex = i;
                    pVideoStream = pFormatContext->streams[i];
                    break;
                }
            }

            if (videoStreamIndex == -1 || pVideoStream == null)
            {
                return new MediaProbeResult(null, null, null, null, IsCorrupt: true, ErrorMessage: "No video stream found");
            }

            double durationSeconds = pFormatContext->duration != ffmpeg.AV_NOPTS_VALUE
                ? pFormatContext->duration / (double)ffmpeg.AV_TIME_BASE
                : (pVideoStream->duration != ffmpeg.AV_NOPTS_VALUE && pVideoStream->time_base.den > 0
                    ? pVideoStream->duration * ffmpeg.av_q2d(pVideoStream->time_base)
                    : 0);

            int width = pVideoStream->codecpar->width;
            int height = pVideoStream->codecpar->height;
            string codec = ffmpeg.avcodec_get_name(pVideoStream->codecpar->codec_id);

            if (width <= 0 || height <= 0)
            {
                return new MediaProbeResult(null, null, null, null, IsCorrupt: true, ErrorMessage: "Invalid dimensions");
            }

            string extendedCacheKey = GetExtendedCacheKey(filePath);
            if (!ExtendedInfoCache.ContainsKey(extendedCacheKey))
            {
                try
                {
                    StoreExtendedInfo(extendedCacheKey, ExtractExtendedInfoFromContext(pFormatContext));
                }
                catch { }
            }

            // 4. Initialize Codec Context & Decoder
            AVCodec* pCodec = ffmpeg.avcodec_find_decoder(pVideoStream->codecpar->codec_id);
            if (pCodec == null)
            {
                return new MediaProbeResult(durationSeconds, width, height, codec, IsCorrupt: false);
            }

            pCodecContext = ffmpeg.avcodec_alloc_context3(pCodec);
            if (ffmpeg.avcodec_parameters_to_context(pCodecContext, pVideoStream->codecpar) < 0)
            {
                return new MediaProbeResult(durationSeconds, width, height, codec, IsCorrupt: false);
            }

            // 5. Attempt Hardware Acceleration (-hwaccel d3d11va) with CPU Fallback
            AVBufferRef* pDeviceRef = AcquireHardwareDeviceRef();
            if (pDeviceRef != null)
            {
                pCodecContext->hw_device_ctx = pDeviceRef;
            }

            if (ffmpeg.avcodec_open2(pCodecContext, pCodec, null) < 0)
            {
                // Fallback to CPU decoding if HW open failed
                if (pCodecContext->hw_device_ctx != null)
                {
                    var hwCtx = pCodecContext->hw_device_ctx;
                    ffmpeg.av_buffer_unref(&hwCtx);
                    pCodecContext->hw_device_ctx = null;
                }

                if (ffmpeg.avcodec_open2(pCodecContext, pCodec, null) < 0)
                {
                    return new MediaProbeResult(durationSeconds, width, height, codec, IsCorrupt: false);
                }
            }

            // 6. Extract Thumbnail and Scrub Strip Frames in Single Pass
            string cacheKey = MediaCacheManager.GenerateCacheKey(filePath, fileInfo.LastWriteTimeUtc.ToString("o"), fileInfo.Length);
            string thumbnailPath = _cacheManager.GetThumbnailPath(cacheKey);
            string scrubDir = _cacheManager.GetScrubStripDirectory(cacheKey);

            pFrame = ffmpeg.av_frame_alloc();
            pFrameRGB = ffmpeg.av_frame_alloc();
            pPacket = ffmpeg.av_packet_alloc();

            int targetThumbWidth = 320;
            int targetThumbHeight = (int)Math.Max(1, Math.Round(height * (320.0 / width)));

            int numPixels = targetThumbWidth * targetThumbHeight;
            byte[] rgbBuffer = new byte[numPixels * 3];

            fixed (byte* pRgbBuffer = rgbBuffer)
            {
                byte_ptrArray4* pDstData = (byte_ptrArray4*)&pFrameRGB->data;
                int_array4* pDstLinesize = (int_array4*)&pFrameRGB->linesize;

                ffmpeg.av_image_fill_arrays(
                    ref *pDstData,
                    ref *pDstLinesize,
                    pRgbBuffer,
                    AVPixelFormat.AV_PIX_FMT_RGB24,
                    targetThumbWidth,
                    targetThumbHeight,
                    1);

                int scrubFrameCount = 10;
                var extractedFramePaths = new List<string>();

                // Target timestamps for scrub strip (~10 frames)
                double stepSeconds = durationSeconds > 0 ? durationSeconds / (scrubFrameCount + 1) : 1.0;
                var targetTimestamps = new List<double>();
                for (int i = 1; i <= scrubFrameCount; i++)
                {
                    targetTimestamps.Add(stepSeconds * i);
                }

                bool thumbnailSaved = false;

                // Seek to each target rather than decoding the file end to end. The old single pass
                // walked the packet stream until it passed the last target (duration x 10/11), so a
                // two-hour file was decoded almost in full for ten 320px frames. Targets ascend, so
                // when seeking is unavailable the same routine still works as one forward pass.
                bool useSeek = durationSeconds > 0 && ffmpeg.avformat_seek_file(
                    pFormatContext, -1, long.MinValue, 0, long.MaxValue, 0) >= 0;
                if (useSeek)
                {
                    ffmpeg.avcodec_flush_buffers(pCodecContext);
                }

                for (int targetIndex = 0; targetIndex < targetTimestamps.Count; targetIndex++)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    // The interrupt callback guards against a *stalled* native read, so its clock is
                    // restarted for each seek-and-decode rather than measuring the whole probe. Left
                    // running from avformat_open_input, the 10s budget covered all ten targets, so a
                    // large file on a busy disk - four probes competing for one spindle is the normal
                    // case - tripped the interrupt and was recorded corrupt. That verdict then stuck
                    // in the database until the file itself changed. Spec §4.1, §7.
                    if (handle.IsAllocated)
                    {
                        handle.Target = Environment.TickCount64;
                    }

                    if (!TryRenderFrameAt(
                            pFormatContext,
                            pCodecContext,
                            pVideoStream,
                            pFrame,
                            pFrameRGB,
                            pPacket,
                            ref pSwsContext,
                            videoStreamIndex,
                            targetTimestamps[targetIndex],
                            seekFirst: useSeek,
                            targetThumbWidth,
                            targetThumbHeight,
                            cancellationToken))
                    {
                        // Past the end of the decodable stream; the remaining targets are too.
                        break;
                    }

                    // The first scrub target sits ~9% in, which is the representative frame the
                    // thumbnail always wanted. Reusing it costs one file write and no extra decode.
                    if (!thumbnailSaved)
                    {
                        SaveRgbFrameToImage(rgbBuffer, targetThumbWidth, targetThumbHeight, thumbnailPath);
                        thumbnailSaved = true;
                    }

                    string framePath = Path.Combine(scrubDir, $"frame_{targetIndex:D2}.webp");
                    SaveRgbFrameToImage(rgbBuffer, targetThumbWidth, targetThumbHeight, framePath);
                    extractedFramePaths.Add(framePath);
                }

                // Nothing matched a target (very short clip, or duration metadata overshoots the
                // real stream): fall back to the first decodable frame so the tile still gets art.
                if (!thumbnailSaved)
                {
                    if (useSeek)
                    {
                        ffmpeg.avformat_seek_file(pFormatContext, -1, long.MinValue, 0, long.MaxValue, 0);
                        ffmpeg.avcodec_flush_buffers(pCodecContext);
                    }

                    if (TryRenderFrameAt(
                            pFormatContext,
                            pCodecContext,
                            pVideoStream,
                            pFrame,
                            pFrameRGB,
                            pPacket,
                            ref pSwsContext,
                            videoStreamIndex,
                            targetSeconds: 0,
                            seekFirst: false,
                            targetThumbWidth,
                            targetThumbHeight,
                            cancellationToken))
                    {
                        SaveRgbFrameToImage(rgbBuffer, targetThumbWidth, targetThumbHeight, thumbnailPath);
                        thumbnailSaved = true;
                    }
                }

                long thumbSizeBytes = File.Exists(thumbnailPath) ? new FileInfo(thumbnailPath).Length : 0;
                if (thumbSizeBytes > 0)
                {
                    _cacheManager.SaveThumbnailMetadata(cacheKey, thumbnailPath, thumbSizeBytes);
                }

                long scrubTotalSize = Directory.Exists(scrubDir)
                    ? new DirectoryInfo(scrubDir).EnumerateFiles().Sum(f => f.Length)
                    : 0;

                if (extractedFramePaths.Count > 0)
                {
                    _cacheManager.SaveScrubStripMetadata(cacheKey, scrubDir, extractedFramePaths.Count, scrubTotalSize);
                }

                return new MediaProbeResult(
                    durationSeconds,
                    width,
                    height,
                    codec,
                    IsCorrupt: false,
                    ErrorMessage: null,
                    ThumbnailPath: thumbnailSaved ? thumbnailPath : null,
                    ScrubStripPath: extractedFramePaths.Count > 0 ? scrubDir : null);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Serilog.Log.Error(ex, "FFmpeg probe failed for file '{FilePath}'", filePath);
            // Truncated / malformed files are recorded status = corrupt without crashing per spec §7
            return new MediaProbeResult(null, null, null, null, IsCorrupt: true, ErrorMessage: ex.Message);
        }
        finally
        {
            // Deterministic disposal of all unmanaged FFmpeg resources per spec §6 & CLAUDE.md
            if (pSwsContext != null) ffmpeg.sws_freeContext(pSwsContext);
            if (pFrameRGB != null) { var ptr = pFrameRGB; ffmpeg.av_frame_free(&ptr); }
            if (pFrame != null) { var ptr = pFrame; ffmpeg.av_frame_free(&ptr); }
            if (pPacket != null) { var ptr = pPacket; ffmpeg.av_packet_free(&ptr); }

            if (pCodecContext != null)
            {
                if (pCodecContext->hw_device_ctx != null)
                {
                    var hwCtx = pCodecContext->hw_device_ctx;
                    ffmpeg.av_buffer_unref(&hwCtx);
                    pCodecContext->hw_device_ctx = null;
                }
                var ptr = pCodecContext;
                ffmpeg.avcodec_free_context(&ptr);
            }

            if (pFormatContext != null)
            {
                pFormatContext->interrupt_callback.callback.Pointer = IntPtr.Zero;
                pFormatContext->interrupt_callback.opaque = null;
                var ptr = pFormatContext;
                ffmpeg.avformat_close_input(&ptr);
            }

            if (handle.IsAllocated)
            {
                handle.Free();
            }
        }
    }

    // Implements spec §4.3 & §7: Positions the decoder at targetSeconds and renders the first frame
    // at or after it into pFrameRGB. Returns false once the stream is exhausted, which tells the
    // caller every later target is out of range too.
    private static bool TryRenderFrameAt(
        AVFormatContext* pFormatContext,
        AVCodecContext* pCodecContext,
        AVStream* pVideoStream,
        AVFrame* pFrame,
        AVFrame* pFrameRGB,
        AVPacket* pPacket,
        ref SwsContext* pSwsContext,
        int videoStreamIndex,
        double targetSeconds,
        bool seekFirst,
        int targetWidth,
        int targetHeight,
        CancellationToken cancellationToken)
    {
        double secondsPerTick = pVideoStream->time_base.den > 0 ? ffmpeg.av_q2d(pVideoStream->time_base) : 0;
        long startTime = pVideoStream->start_time != ffmpeg.AV_NOPTS_VALUE ? pVideoStream->start_time : 0;

        if (seekFirst)
        {
            // AVSEEK_FLAG_BACKWARD lands on the keyframe at or before the target, so the frames
            // decoded from there are guaranteed to reach it.
            long targetTicks = secondsPerTick > 0 ? (long)(targetSeconds / secondsPerTick) + startTime : startTime;
            if (ffmpeg.av_seek_frame(pFormatContext, videoStreamIndex, targetTicks, ffmpeg.AVSEEK_FLAG_BACKWARD) < 0)
            {
                return false;
            }

            ffmpeg.avcodec_flush_buffers(pCodecContext);
        }

        // Applies only after a seek, where the target is at most a GOP away: overshooting it by this
        // much means the timestamps are not usable, and continuing would walk the whole stream -
        // exactly the cost seeking exists to avoid. It must NOT bound the no-seek path, where the
        // first target legitimately sits thousands of frames in and EOF is the natural bound.
        const int MaxFramesPerTarget = 900;
        int examined = 0;
        bool draining = false;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!draining)
            {
                if (ffmpeg.av_read_frame(pFormatContext, pPacket) < 0)
                {
                    // End of stream: flush the decoder so frames still buffered inside it count.
                    draining = true;
                    ffmpeg.avcodec_send_packet(pCodecContext, null);
                }
                else
                {
                    if (pPacket->stream_index != videoStreamIndex)
                    {
                        ffmpeg.av_packet_unref(pPacket);
                        continue;
                    }

                    ffmpeg.avcodec_send_packet(pCodecContext, pPacket);
                    ffmpeg.av_packet_unref(pPacket);
                }
            }

            while (ffmpeg.avcodec_receive_frame(pCodecContext, pFrame) == 0)
            {
                examined++;

                long rawPts = pFrame->pts != ffmpeg.AV_NOPTS_VALUE ? pFrame->pts : pFrame->best_effort_timestamp;
                bool hasPts = rawPts != ffmpeg.AV_NOPTS_VALUE && secondsPerTick > 0;
                double framePtsSeconds = hasPts ? (rawPts - startTime) * secondsPerTick : 0;

                // With no usable timestamp there is nothing to compare against, so take the first
                // frame the decoder produces instead of scanning the file looking for a match.
                bool overshotSeekBudget = seekFirst && examined >= MaxFramesPerTarget;
                if (hasPts && framePtsSeconds < targetSeconds && !overshotSeekBudget)
                {
                    continue;
                }

                if (TryRenderFrameToRgb(pFrame, pFrameRGB, ref pSwsContext, targetWidth, targetHeight))
                {
                    return true;
                }

                // Hardware readback or scaler setup failed for this frame; try the next one.
            }

            if (draining)
            {
                return false;
            }
        }
    }

    // Implements spec §7: Converts one decoded frame - software or D3D11VA - into the RGB24 buffer
    // backing pFrameRGB. Returns false when the frame cannot be made readable on the CPU.
    private static bool TryRenderFrameToRgb(
        AVFrame* pFrame,
        AVFrame* pFrameRGB,
        ref SwsContext* pSwsContext,
        int targetWidth,
        int targetHeight)
    {
        AVPixelFormat srcFormat = (AVPixelFormat)pFrame->format;
        AVFrame* pSoftwareFrame = pFrame;
        AVFrame* pSwFrameAlloc = null;

        // If D3D11VA HW frame, transfer to software frame first
        if (pFrame->format == (int)AVPixelFormat.AV_PIX_FMT_D3D11)
        {
            pSwFrameAlloc = ffmpeg.av_frame_alloc();
            if (ffmpeg.av_hwframe_transfer_data(pSwFrameAlloc, pFrame, 0) == 0)
            {
                pSoftwareFrame = pSwFrameAlloc;
                srcFormat = (AVPixelFormat)pSoftwareFrame->format;
            }
            else
            {
                // GPU->CPU readback failed. data[0] is still an ID3D11Texture2D handle, not pixel
                // data — handing it to sws_scale reads native memory as a byte buffer and
                // access-violates. Drop the frame.
                var failedPtr = pSwFrameAlloc;
                ffmpeg.av_frame_free(&failedPtr);
                return false;
            }
        }

        try
        {
            pSwsContext = ffmpeg.sws_getCachedContext(
                pSwsContext,
                pSoftwareFrame->width,
                pSoftwareFrame->height,
                srcFormat,
                targetWidth,
                targetHeight,
                AVPixelFormat.AV_PIX_FMT_RGB24,
                2, // SWS_BILINEAR = 2
                null, null, null);

            if (pSwsContext == null)
            {
                return false;
            }

            ffmpeg.sws_scale(
                pSwsContext,
                pSoftwareFrame->data,
                pSoftwareFrame->linesize,
                0,
                pSoftwareFrame->height,
                pFrameRGB->data,
                pFrameRGB->linesize);

            return true;
        }
        finally
        {
            if (pSwFrameAlloc != null)
            {
                var swPtr = pSwFrameAlloc;
                ffmpeg.av_frame_free(&swPtr);
            }
        }
    }

    // Implements spec §4.3 & §7: WebP encoder used for every thumbnail and scrub-strip frame.
    // ImageSharp's default encoding method spends ~120ms on a 320px frame; at 11 images per probed
    // file that made encoding, not decoding, the dominant cost of the whole probe pass. Fastest
    // measures ~12ms for the same frame AND produces a slightly smaller file at this size, so there
    // is no quality or footprint trade-off being made here. Encoder options are immutable, so one
    // shared instance is safe across the concurrent probe threads.
    private static readonly WebpEncoder ThumbnailEncoder = new()
    {
        FileFormat = WebpFileFormatType.Lossy,
        Quality = 75,
        Method = WebpEncodingMethod.Fastest
    };

    private static void SaveRgbFrameToImage(byte[] rgbBuffer, int width, int height, string outputPath)
    {
        string? dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
        }

        using var image = Image.LoadPixelData<Rgb24>(rgbBuffer, width, height);
        image.Save(outputPath, ThumbnailEncoder);
    }
}
