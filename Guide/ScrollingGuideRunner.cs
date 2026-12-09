using System.Diagnostics;
using System.Runtime.InteropServices;
using Guide.Ads;
using Guide.Core;
using Guide.Core.Ads;
using Guide.Core.Data;
using Guide.Core.Data.ChannelsDVR;
using Guide.Core.Logging;
using Guide.Core.Model.Listings;
using Guide.Core.SDL;
using Guide.Core.SDL.Esquire;
using Guide.Core.SDL.Wrappers;
using Guide.Core.Utilities;
using Guide.Streaming;
using Microsoft.Extensions.Logging;
using SDL3;

namespace Guide;

// Open ideas:
// - Add more listings providers (the guide logo, the copyright, "sbs", now playing on Plex) and a way
//   to put their listings in order.
// - Add a "top content provider" that supplies images or videos (with a run time) above the guide.
// - Move the ESQ-specific code out of this class.

// Scrolls the rows of the guide below the time bar. Each frame:
// 1. Make the textures that the frame needs (rows, clock, labels, ads, overlays).
// 2. Draw the background, the ad, the visible rows, the time bar and the overlays.
// 3. Move the scroll and the time bar roll for the next frame.
//
// With a stream or without a window, the guide draws to the "stage": a texture with the picture of ESQ on a TV, at
// scale 1 (see TvPicture). The stream takes its pictures from the stage. The window, if there is one, shows the part
// of the stage that the stream shows.
public class ScrollingGuideRunner : IDisposable
{
    private const string FiraCodeFontKey = "FiraCode";

    // The log overlay (L key) starts this number of lines above the bottom of the window.
    private const int LogOverlayLines = 50;

    // The number of pixels of background color above the time bar.
    private const int TimeBarTopBand = 2;

    // At 60 Hz a frame has about 16.7 ms. Log a frame that takes much longer.
    private const int SlowFrameMilliseconds = 50;

    // The frame time with the 30 FPS limit (T key).
    private const int ThirtyFpsFrameMilliseconds = 33;

    // The FPS overlay shows the average of this number of frames, and changes every 30 frames.
    private const int FpsAverageFrames = 10;
    private const int FpsUpdateFrames = 30;

    // Start the next load of the listings when this number of listings (or fewer) remain.
    private const int ListingsLoadThreshold = 5;

    // The number of row textures to make ahead of time.
    private const int ReadyRowsTarget = 2;

    private readonly ILogger _logger;
    private readonly RunnerOptions _options;
    private readonly Stopwatch _runTime = new();
    private readonly FontManager _fontManager;
    private readonly IGuideThemeProvider _theme;
    private readonly ContainedLineLogger _containedLineLogger;

    // The durations of the most recent frames, in milliseconds, for the FPS overlay.
    private readonly Queue<double> _frameTimes = new();

    // The rows in the guide, from the top. The first row can be partly above the guide.
    private readonly Queue<GuideRow> _rows = new();

    private int _fpsUpdateCountdown;
    private IntPtr _window;
    private IntPtr _renderer;
    private bool _running;
    private bool _showLogs;
    private bool _showFps;
    private bool _vsync = true;
    private bool _fullscreen;
    private bool _thirtyFpsLimit;
    private FullscreenMode _currentFullscreenMode;
    private long _lastLinesLoggedCount = -1;
    private readonly List<Texture> _logTextures = [];
    private Texture? _fpsTexture;

    // The distance in scaled pixels from the top of the first row in the queue to the top of the guide.
    private int _scrollOffset;

    // Listings from the loader that do not have a row texture yet.
    private readonly Queue<IListing> _pendingListings = new();

    // Row textures made ahead of time, one per frame, before the guide needs them.
    private readonly Queue<GuideRow> _readyRows = new();

    // The part of a scaled pixel that the scroll moved, but did not show yet.
    private double _scrollRemainder;
    private TimeSpan _lastScrollTime;
    private TimeSpan _pauseEndTime;
    private int _standByCycleIndex;
    private int _screenshotIndex;
    private double _nextScreenshotSeconds;

    // The time of the first column that the labels of the time bar show, and the header row that rolls in.
    private DateTime? _timeBarLabelsStartTime;
    private DateTime? _incomingHeaderStartTime;
    private float _timeBarRollProgress;
    private readonly HashSet<DateTime> _labelsStartTimes = [];

    private ListingsLoader? _listingsLoader;

    private readonly bool _headless;
    private readonly List<PosixSignalRegistration> _signalRegistrations = [];
    private nint _headlessSurface;
    private Texture? _stage;
    private uint[] _stagePixels = [];
    private VideoStream? _stream;
    private MusicQueue? _music;
    private AdRotation? _ads;

    // In the frames that the stream asks for: the time of the guide, from the clock of the stream.
    private TimeSpan? _frameTime;
    private bool _captureFrame;
    private long _headlessFrame;

    public ScrollingGuideRunner(ILogger logger, RunnerOptions options)
    {
        _options = options;
        _headless = options.Headless;

        // Without a window, the guide needs only the events of SDL (for example, Ctrl-C gives a quit event). It then
        // runs on a host with no display.
        if (!SDL.Init(_headless ? SDL.InitFlags.Events : SDL.InitFlags.Video))
        {
            throw new Exception($"There was an issue initializing SDL. {SDL.GetError()}");
        }

        _ = TTF.Init();

        _logger = logger;
        _fontManager = new FontManager(logger);
        _theme = new EsquireGuideThemeProvider(_logger, options.Aspect);
        _currentFullscreenMode = _theme.DefaultFullscreenMode;
        _containedLineLogger = ContainedLineLoggerProvider.Logger;
    }

    // The time of the guide. The scroll, its pauses, the ads and the screenshots use it. With a stream and no window,
    // it is the time of the picture that the stream asks for, so the scroll moves the same distance in each picture.
    private TimeSpan GuideTime => _frameTime ?? _runTime.Elapsed;

    // True if the guide draws to the stage, not directly to the window.
    private bool UsesStage => _stage != null;

    public void Run()
    {
        Setup();

        var stopWatch = new Stopwatch();
        while (_running)
        {
            stopWatch.Restart();

            PollEvents();
            if (!WaitForHeadlessFrame())
                continue;
            Render();

            if (_thirtyFpsLimit && !_headless)
            {
                var delay = ThirtyFpsFrameMilliseconds - (int)stopWatch.Elapsed.TotalMilliseconds;
                if (delay > 0)
                    Thread.Sleep(delay);
            }

            var frameMilliseconds = stopWatch.Elapsed.TotalMilliseconds;
            if (frameMilliseconds > SlowFrameMilliseconds)
                _logger.LogWarning("Slow frame: {Milliseconds:0} ms at {Seconds:0.00} s", frameMilliseconds,
                    _runTime.Elapsed.TotalSeconds);

            if (_frameTimes.Count >= FpsAverageFrames)
                _frameTimes.Dequeue();
            _frameTimes.Enqueue(frameMilliseconds);
        }
    }

    // Without a window, wait until the next picture: the stream asks for it, or 29.97 pictures each second come
    // without a stream. False if no picture is necessary yet.
    private bool WaitForHeadlessFrame()
    {
        if (!_headless)
            return true;

        if (_stream != null)
        {
            if (!_stream.WaitForFrameRequest(TimeSpan.FromMilliseconds(100), out var frame))
                return false;

            _frameTime = TimeSpan.FromSeconds(frame / VideoStream.FramesPerSecond);
            _captureFrame = true;
            return true;
        }

        var time = TimeSpan.FromSeconds(_headlessFrame++ / VideoStream.FramesPerSecond);
        var wait = time - _runTime.Elapsed;
        if (wait > TimeSpan.Zero)
            Thread.Sleep(wait);
        _frameTime = time;
        return true;
    }

    private void Setup()
    {
        var tv = _theme.TvPicture;
        if (_headless)
        {
            // The software renderer draws to a surface in memory.
            _headlessSurface = SDL.CreateSurface(tv.Width, tv.Height, SDL.PixelFormat.ARGB8888);
            _renderer = _headlessSurface == IntPtr.Zero ? IntPtr.Zero : SDL.CreateSoftwareRenderer(_headlessSurface);
        }
        else
        {
            var streaming = _options.StreamPort != null;
            _window = SDL.CreateWindow("Guide",
                streaming ? (int)Math.Round(tv.AreaHeight * tv.AspectRatio) : _theme.DefaultWindowWidth,
                streaming ? tv.AreaHeight : _theme.DefaultWindowHeight,
                SDL.WindowFlags.HighPixelDensity | SDL.WindowFlags.InputFocus |
                (streaming ? SDL.WindowFlags.Resizable : 0));

            if (_window == IntPtr.Zero)
            {
                throw new Exception($"There was an issue creating the window. {SDL.GetError()}");
            }

            _renderer = SDL.CreateRenderer(_window, "");
        }

        if (_renderer == IntPtr.Zero)
        {
            throw new Exception($"There was an issue creating the renderer. {SDL.GetError()}");
        }

        _ = SDL.SetRenderDrawBlendMode(_renderer, SDL.BlendMode.Blend);

        _theme.SetRenderer(_renderer);

        if (_headless || _options.StreamPort != null)
            SetUpStage();

        if (_options.AdsDirectory != null)
        {
            try
            {
                _ads = new AdRotation(_logger, AdSettings.Read(_options.AdsDirectory),
                    TimeSpan.FromSeconds(_options.AdSeconds));
            }
            catch (Exception e) when (e is FormatException or System.Text.Json.JsonException)
            {
                throw new Exception($"The file {AdSettings.SettingsFile} of the ads has an error: {e.Message}", e);
            }

            _ads.Load(_renderer);
        }

        if (_options.StreamPort is { } port)
            StartStream(port);

        if (_options.StartTime.HasValue)
            Clock.Offset = _options.StartTime.Value - DateTime.Now;

        IListingsDataProvider provider = _options.UseSampleListings
            ? new SampleListingsDataProvider()
            : new ChannelsDVRListingsDataProvider(_logger, _options.ChannelsDvrAddress);
        _listingsLoader = new ListingsLoader(_logger, provider);
        _listingsLoader.Request();

        if (!_headless)
        {
            SetFullscreen();
            SetVSync();
        }

        if (UsesStage)
            SetWindowSize();
        else
            SetScaleFromWindowSize();

        // Stop the loop for Ctrl-C (SIGINT) and for SIGTERM, for example from a service manager. Then Dispose stops
        // ffmpeg and removes the files of the stream. .NET handles these signals before SDL can.
        foreach (var signal in new[] { PosixSignal.SIGINT, PosixSignal.SIGTERM })
        {
            _signalRegistrations.Add(PosixSignalRegistration.Create(signal, context =>
            {
                context.Cancel = true;
                _logger.LogInformation("Signal {Signal}: stopping", context.Signal);
                _running = false;
            }));
        }

        _running = true;
        _nextScreenshotSeconds = _options.ScreenshotDelaySeconds;
        _runTime.Start();
    }

    // The stage has the picture of ESQ at scale 1. The canvas of the guide has its usual place in that picture.
    private void SetUpStage()
    {
        var tv = _theme.TvPicture;
        Configuration.Scale = 1;
        Configuration.X = tv.CanvasX;
        Configuration.Y = tv.CanvasY;
        Configuration.DrawableWidth = Configuration.RenderedWidth = _theme.DefaultWindowWidth;
        Configuration.DrawableHeight = Configuration.RenderedHeight = _theme.DefaultWindowHeight;

        _stage = new Texture(_renderer, tv.Width, tv.Height);
        _ = SDL.SetTextureBlendMode(_stage.SdlTexture, SDL.BlendMode.None);
        _ = SDL.SetTextureScaleMode(_stage.SdlTexture, SDL.ScaleMode.Linear);
        _stagePixels = new uint[tv.Width * tv.Height];
        _logger.LogInformation("[Stage] {Width} x {Height}, canvas at {X}, {Y}", tv.Width, tv.Height, tv.CanvasX,
            tv.CanvasY);
    }

    // The part of the stage that the stream shows.
    private StreamCrop? GetStreamCrop()
    {
        if (_options.StreamCrop == StreamCropMode.Full)
            return null;

        var tv = _theme.TvPicture;
        var x = Math.Clamp(tv.AreaX + _options.StreamCropShift, 0, tv.Width - tv.AreaWidth) & ~1;
        return new StreamCrop(x, tv.AreaY, tv.AreaWidth, tv.AreaHeight);
    }

    private void StartStream(int port)
    {
        if (!StreamEncoder.IsAvailable())
            throw new Exception("The stream needs ffmpeg, and ffmpeg is not on the PATH.");

        _music = new MusicQueue(_logger)
        {
            Loop = true,
            Gap = TimeSpan.FromSeconds(_options.StreamAudioGapSeconds)
        };

        if (_options.StreamAudio != null)
        {
            var files = PlaylistFile.Read(_options.StreamAudio);
            if (files.Count == 0)
                _logger.LogWarning("The audio playlist {Playlist} has no audio files.", _options.StreamAudio);
            foreach (var file in files)
                _music.Add(file);
            _logger.LogInformation("Music: {Count} files from {Playlist}", files.Count, _options.StreamAudio);
        }

        var tv = _theme.TvPicture;
        _stream = new VideoStream(new StreamSettings
        {
            Port = port,
            ChannelName = _options.StreamName,
            PictureWidth = tv.Width,
            PictureHeight = tv.Height,
            Crop = GetStreamCrop(),
            AspectRatio = tv.AspectRatio,
            Filter = _options.StreamFilter,
            Encoder = StreamEncoder.Choose(_options.StreamCodec, _options.StreamEncoder, _logger),
            FfmpegFilter = _options.StreamFfmpegFilter
        }, _music, _logger, _ads != null ? [new AdRequests(_ads)] : []);
    }

    // Read the stage, and send it to the stream.
    private unsafe void CaptureStage()
    {
        var read = SDL.RenderReadPixels(_renderer, null);
        if (read == IntPtr.Zero)
        {
            _logger.LogError("Unable to read the stage: {Error}", SDL.GetError());
            return;
        }

        using var readSurface = new Surface(read);
        var converted = SDL.ConvertSurface(read, SDL.PixelFormat.ARGB8888);
        if (converted == IntPtr.Zero)
        {
            _logger.LogError("Unable to convert the stage: {Error}", SDL.GetError());
            return;
        }

        using var _ = new Surface(converted);
        var surface = Marshal.PtrToStructure<SDL.Surface>(converted);
        var width = Math.Min(surface.Width, _theme.TvPicture.Width);
        for (var y = 0; y < Math.Min(surface.Height, _theme.TvPicture.Height); y++)
        {
            var row = new ReadOnlySpan<uint>((void*)(surface.Pixels + y * surface.Pitch), width);
            row.CopyTo(_stagePixels.AsSpan(y * _theme.TvPicture.Width));
        }

        _stream!.Submit(_stagePixels);
    }

    // With the stage, the window shows the part of the stage that the stream shows, at the aspect ratio of the TV.
    private void SetWindowSize()
    {
        if (_window == IntPtr.Zero)
        {
            Configuration.WindowWidth = _theme.TvPicture.Width;
            Configuration.WindowHeight = _theme.TvPicture.Height;
            return;
        }

        _ = SDL.GetWindowSizeInPixels(_window, out var width, out var height);
        Configuration.WindowWidth = width;
        Configuration.WindowHeight = height;
        _logger.LogInformation(@"[Window] Window Size: {Width} x {Height}", width, height);
    }

    // Draw the stage to the window, as large as the window permits, at the aspect ratio of the TV.
    private void DrawStageToWindow()
    {
        var tv = _theme.TvPicture;
        var crop = GetStreamCrop();
        var source = crop is { } area
            ? new SDL.FRect { X = area.X, Y = area.Y, W = area.Width, H = area.Height }
            : new SDL.FRect { X = 0, Y = 0, W = tv.Width, H = tv.Height };

        float windowWidth = Configuration.WindowWidth;
        float windowHeight = Configuration.WindowHeight;
        var aspectRatio = (float)tv.AspectRatio;
        var height = Math.Min(windowHeight, windowWidth / aspectRatio);
        var width = height * aspectRatio;

        _ = SDL.RenderTexture(_renderer, _stage!.SdlTexture, source, new SDL.FRect
        {
            X = (windowWidth - width) / 2, Y = (windowHeight - height) / 2, W = width, H = height
        });
    }

    private void SaveScreenshot(string path)
    {
        var surface = SDL.RenderReadPixels(_renderer, null);
        if (surface == IntPtr.Zero)
        {
            _logger.LogError("Unable to read the window pixels: {Error}", SDL.GetError());
            return;
        }

        using var _ = new Surface(surface);
        if (Image.SavePNG(surface, path))
            _logger.LogInformation("Saved screenshot to {Path}", Path.GetFullPath(path));
        else
            _logger.LogError("Unable to save screenshot to {Path}: {Error}", path, SDL.GetError());
    }

    private void SetScaleFromWindowSize()
    {
        _ = SDL.GetWindowSizeInPixels(_window, out var windowWidthPixels, out var windowHeightPixels);
        Configuration.WindowWidth = windowWidthPixels;
        Configuration.WindowHeight = windowHeightPixels;
        _logger.LogInformation(@"[Window] Window Size: {Width} x {Height}", windowWidthPixels, windowHeightPixels);

        var rawWidthScale = (float)windowWidthPixels / _theme.DefaultWindowWidth;
        var rawHeightScale = (float)windowHeightPixels / _theme.DefaultWindowHeight;
        _logger.LogInformation(@"[Window] Scales: {Width} x {Height}", rawWidthScale, rawHeightScale);

        var smallerScale = rawWidthScale > rawHeightScale ? rawHeightScale : rawWidthScale;
        Configuration.Scale = (int)float.Floor(smallerScale);
        _logger.LogInformation(@"[Window] Scale: {Scale}x", Configuration.Scale);

        switch (_currentFullscreenMode)
        {
            case FullscreenMode.Letterbox:
                _logger.LogInformation($"Using fullscreen mode: {FullscreenMode.Letterbox}");

                Configuration.DrawableWidth = Configuration.Scale * _theme.DefaultWindowWidth;
                Configuration.DrawableHeight = Configuration.Scale * _theme.DefaultWindowHeight;
                _logger.LogInformation(@"[Window] Drawable Size: {Width} x {Height}", Configuration.DrawableWidth,
                    Configuration.DrawableHeight);

                Configuration.X = (windowWidthPixels - Configuration.DrawableWidth) / 2;
                Configuration.Y = (windowHeightPixels - Configuration.DrawableHeight) / 2;
                _logger.LogInformation(@"[Window] Offset: {Width} x {Height}", Configuration.X, Configuration.Y);

                Configuration.RenderedWidth = Configuration.DrawableWidth;
                Configuration.RenderedHeight = Configuration.DrawableHeight;
                break;
            case FullscreenMode.ZoomedFill:
                _logger.LogInformation($"Using fullscreen mode: {FullscreenMode.ZoomedFill}");

                Configuration.DrawableWidth = Configuration.Scale * _theme.DefaultWindowWidth;
                Configuration.DrawableHeight = Configuration.Scale * _theme.DefaultWindowHeight;
                _logger.LogInformation(@"[Window] Drawable Size: {Width} x {Height}", Configuration.DrawableWidth,
                    Configuration.DrawableHeight);

                Configuration.RenderedWidth = (int)(smallerScale * _theme.DefaultWindowWidth);
                Configuration.RenderedHeight = (int)(smallerScale * _theme.DefaultWindowHeight);
                _logger.LogInformation(@"[Window] Rendered: {Width} x {Height}", Configuration.RenderedWidth, Configuration.RenderedHeight);

                Configuration.X = (windowWidthPixels - Configuration.RenderedWidth) / 2;
                Configuration.Y = (windowHeightPixels - Configuration.RenderedHeight) / 2;
                _logger.LogInformation(@"[Window] Offset: {Width} x {Height}", Configuration.X, Configuration.Y);
                break;
            default:
                // Default: ScaledFill
                _logger.LogInformation($"Using fullscreen mode: {FullscreenMode.ScaledFill}");

                Configuration.DrawableWidth = windowWidthPixels;
                Configuration.DrawableHeight = windowHeightPixels;
                _logger.LogInformation(@"[Window] Drawable Size: {Width} x {Height}", Configuration.DrawableWidth,
                    Configuration.DrawableHeight);

                Configuration.X = 0;
                Configuration.Y = 0;
                _logger.LogInformation(@"[Window] Offset: {Width} x {Height}", Configuration.X, Configuration.Y);

                Configuration.RenderedWidth = Configuration.DrawableWidth;
                Configuration.RenderedHeight = Configuration.DrawableHeight;
                break;
        }
    }

    private void SetFullscreen()
    {
        _logger.LogInformation($"SDL: Setting fullscreen to: {_fullscreen}");
        _ = SDL.SetWindowFullscreen(_window, _fullscreen);
    }

    private void SetVSync()
    {
        _logger.LogInformation($"SDL: Setting vsync to: {_vsync}");
        _ = SDL.SetRenderVSync(_renderer, _vsync ? 1 : 0);
    }

    private void PollEvents()
    {
        while (SDL.PollEvent(out var sdlEvent))
        {
            if (sdlEvent.Type == (uint)SDL.EventType.Quit)
            {
                _logger.LogInformation("SDL: Quit event encountered.");
                _running = false;
            }
            else if (sdlEvent.Type == (uint)SDL.EventType.KeyDown)
            {
                switch (sdlEvent.Key.Key)
                {
                    case SDL.Keycode.D:
                        if (!_rows.TryDequeue(out var removedRow))
                            break;
                        _scrollOffset = Math.Max(0, _scrollOffset - removedRow.Height);
                        removedRow.Dispose();
                        _logger.LogInformation("Destroying current first row texture");
                        break;
                    case SDL.Keycode.F when !_headless:
                        _fullscreen = !_fullscreen;
                        SetFullscreen();
                        break;
                    case SDL.Keycode.L:
                        _showLogs = !_showLogs;
                        _logger.LogInformation("Show logs: {ShowLogs}", _showLogs);
                        break;
                    case SDL.Keycode.M:
                        _currentFullscreenMode = _currentFullscreenMode switch
                        {
                            FullscreenMode.ScaledFill => FullscreenMode.ZoomedFill,
                            FullscreenMode.ZoomedFill => FullscreenMode.Letterbox,
                            _ => FullscreenMode.ScaledFill
                        };

                        _logger.LogInformation("Fullscreen mode change: {FullscreenMode}", _currentFullscreenMode);

                        if (_fullscreen && !UsesStage)
                        {
                            SetScaleFromWindowSize();
                            ResetGuideTextures();
                        }
                        break;
                    case SDL.Keycode.T:
                        _thirtyFpsLimit = !_thirtyFpsLimit;
                        _logger.LogInformation("30 FPS Limit: {ThirtyFpsLimit}", _thirtyFpsLimit);
                        break;
                    case SDL.Keycode.S:
                        SaveScreenshot($"guide-{DateTime.Now:yyyyMMdd-HHmmss}.png");
                        break;
                    case SDL.Keycode.Q:
                        _logger.LogInformation("Quitting");
                        _running = false;
                        break;
                    case SDL.Keycode.P:
                        _showFps = !_showFps;
                        _logger.LogInformation("Show fps: {ShowFps}", _showFps);
                        break;
                    case SDL.Keycode.V when !_headless:
                        _vsync = !_vsync;
                        SetVSync();
                        break;
                }
            }
            else if (sdlEvent.Type == (uint)SDL.EventType.WindowPixelSizeChanged)
            {
                if (UsesStage)
                {
                    // The stage has a fixed size. Only the picture in the window changes.
                    SetWindowSize();
                }
                else
                {
                    SetScaleFromWindowSize();
                    ResetGuideTextures();
                }
            }
        }
    }

    // The scale changed, so the textures must be made again at the new scale.
    // The guide starts again at the next listing.
    private void ResetGuideTextures()
    {
        while (_rows.TryDequeue(out var row))
            row.Dispose();

        while (_readyRows.TryDequeue(out var row))
            row.Dispose();

        _theme.ClearCachedTextures();
        _scrollOffset = 0;

        // Make the overlay textures again at the new scale.
        _lastLinesLoggedCount = -1;
        _fpsUpdateCountdown = 0;
    }

    private int GetQueueHeight()
    {
        return _rows.Sum(row => row.Height);
    }

    private void Render()
    {
        var scale = Configuration.Scale;

        // The guide is at the bottom of the screen. The time bar is above it, with a small gap.
        var screenWidth = _theme.DefaultWindowWidth * scale;
        var guideHeight = _theme.GuideHeight * scale;
        var guideY = Configuration.Y + Configuration.RenderedHeight - guideHeight;
        var timeBarY = guideY - (_theme.TimeBarHeight + _theme.TimeBarGap) * scale;
        var timeBarX = Configuration.X + (screenWidth - _theme.GridWidth * scale) / 2f;

        // Use one time for all of the frame, so that the clock and the labels agree.
        var now = Clock.Now;

        // Draw to textures before the first draw to the window in this frame. After a draw to the
        // window, a change of render target waits for the next display refresh (with vsync).
        FillRowQueue(guideHeight);
        PrepareNextRow();
        PrepareTimeBar(now);
        _ads?.Update(GuideTime);
        if (_showLogs && !_headless) UpdateLogTextures();
        if (_showFps && !_headless) UpdateFpsTexture();

        UpdateScroll(guideHeight);

        // With a window, send a picture to the stream when it asks for one.
        var capture = _captureFrame || (_stream != null && !_headless &&
                                        _stream.WaitForFrameRequest(TimeSpan.Zero, out _));
        _captureFrame = false;

        _ = SDL.SetRenderTarget(_renderer, _stage?.SdlTexture ?? IntPtr.Zero);
        _ = InternalSDL3.SetRenderDrawColor(_renderer, Colors.Black0);
        _ = SDL.RenderClear(_renderer);

        DrawScene(timeBarX, timeBarY, guideY, guideHeight, screenWidth);

        if (UsesStage)
        {
            if (capture)
                CaptureStage();
            SaveScheduledScreenshot();

            _ = SDL.SetRenderTarget(_renderer, IntPtr.Zero);
            if (_headless)
                return;

            _ = InternalSDL3.SetRenderDrawColor(_renderer, Colors.Black0);
            _ = SDL.RenderClear(_renderer);
            DrawStageToWindow();
        }

        if (_showLogs) DrawLogs();
        if (_showFps) DrawFps();

        if (!UsesStage)
            SaveScheduledScreenshot();

        _ = SDL.RenderPresent(_renderer);
    }

    // Draw the background, the ad, the rows and the time bar on the current render target.
    private void DrawScene(float timeBarX, float timeBarY, float guideY, int guideHeight, int screenWidth)
    {
        var scale = Configuration.Scale;

        // The area of the screen: the stage, or the canvas in the window.
        var tv = _theme.TvPicture;
        var scene = UsesStage
            ? new SDL.FRect { X = 0, Y = 0, W = tv.Width, H = tv.Height }
            : new SDL.FRect { X = Configuration.X, Y = Configuration.Y, W = screenWidth, H = Configuration.RenderedHeight };

        // ESQ fills the screen below a band above the time bar with the background color.
        var backgroundTop = timeBarY - TimeBarTopBand * scale;
        _ = InternalSDL3.SetRenderDrawColor(_renderer, _theme.DefaultGuideBackground);
        _ = SDL.RenderFillRect(_renderer, new SDL.FRect
        {
            X = scene.X, Y = backgroundTop, W = scene.W, H = scene.Y + scene.H - backgroundTop
        });

        if (_ads != null)
        {
            var adArea = _theme.AdArea;
            _ads.Draw(_renderer,
                new SDL.FRect { X = scene.X, Y = scene.Y, W = scene.W, H = backgroundTop - scene.Y },
                new SDL.FRect
                {
                    X = Configuration.X + adArea.X * scale,
                    Y = Configuration.Y + adArea.Y * scale,
                    W = adArea.W * scale,
                    H = adArea.H * scale
                });
        }

        DrawRows(guideY, guideHeight, screenWidth);
        _theme.DrawTimeBar(timeBarX, timeBarY, _timeBarLabelsStartTime!.Value, _incomingHeaderStartTime,
            _timeBarRollProgress);
    }

    // Move the scroll by the time since the last frame, then update the time bar roll and remove
    // the rows that moved above the guide.
    private void UpdateScroll(int guideHeight)
    {
        var scrollStep = GetScrollStep();
        var rowsBelow = GetQueueHeight() - (_scrollOffset + guideHeight);

        // When no rows are below the guide, the scroll waits for the loader to supply more listings.
        if (rowsBelow > 0)
            ScrollBy(Math.Min(scrollStep, rowsBelow));

        UpdateTimeBarRoll();
        RemoveRowsAboveGuide();
    }

    // Save the screenshots that the command line options ask for, then stop the guide after the last one.
    private void SaveScheduledScreenshot()
    {
        if (_options.ScreenshotPath == null || GuideTime.TotalSeconds < _nextScreenshotSeconds)
            return;

        if (_options.ScreenshotCount <= 1)
        {
            SaveScreenshot(_options.ScreenshotPath);
            _running = false;
            return;
        }

        // Save a series: name-000.png, name-001.png, and so on.
        var path = Path.Combine(Path.GetDirectoryName(_options.ScreenshotPath) ?? ".",
            $"{Path.GetFileNameWithoutExtension(_options.ScreenshotPath)}-{_screenshotIndex:000}.png");
        SaveScreenshot(path);
        _screenshotIndex++;
        _nextScreenshotSeconds += _options.ScreenshotIntervalSeconds;
        _running = _screenshotIndex < _options.ScreenshotCount;
    }

    // Make the clock and the labels that the time bar can show in this frame: the current labels,
    // and the labels of each header row in the queue, which can roll in.
    private void PrepareTimeBar(DateTime now)
    {
        _timeBarLabelsStartTime ??= Time.ClampToNextHalfHourIfTenMinutesAway(now);

        _labelsStartTimes.Clear();
        _labelsStartTimes.Add(_timeBarLabelsStartTime.Value);
        foreach (var row in _rows)
        {
            if (row.HeaderStartTime.HasValue)
                _labelsStartTimes.Add(row.HeaderStartTime.Value);
        }

        _theme.PrepareTimeBar(now, _labelsStartTimes);
    }

    // The number of scaled pixels to scroll in this frame. It depends on the time, not on the frame rate.
    private int GetScrollStep()
    {
        var now = GuideTime;
        var elapsed = now - _lastScrollTime;
        _lastScrollTime = now;

        if (now < _pauseEndTime)
            return 0;

        // Do not make up for a long frame, for example while the window moves.
        var seconds = Math.Min(elapsed.TotalSeconds, 0.1);
        _scrollRemainder += seconds * _theme.ScrollPixelsPerSecond * Configuration.Scale;

        // A step of the stream clock moves the scroll by 1 pixel, but a float can give 0.99999. A small tolerance
        // keeps each step at 1 pixel, so that the scroll does not stop for one picture and then move 2 pixels.
        var step = (int)(_scrollRemainder + 0.001);
        _scrollRemainder -= step;
        return step;
    }

    // Scroll down by a number of scaled pixels. Stop at the top of a row that pauses the scroll.
    private void ScrollBy(int step)
    {
        var rowTop = 0;
        using var rows = _rows.GetEnumerator();

        while (rows.MoveNext())
        {
            var row = rows.Current;

            if (rowTop > _scrollOffset + step)
                break;

            if (row.Pause > TimeSpan.Zero && !row.PauseDone && rowTop >= _scrollOffset)
            {
                row.PauseDone = true;

                // Measured on ESQ: the row directly after a row that stopped the scroll does not stop it.
                if (rows.MoveNext())
                    rows.Current.PauseDone = true;

                _scrollOffset = rowTop;
                _pauseEndTime = GuideTime + row.Pause;
                _logger.LogInformation("Scroll paused for {Seconds} s at {Time:0.00} s", row.Pause.TotalSeconds, GuideTime.TotalSeconds);
                _scrollRemainder = 0;
                return;
            }

            rowTop += row.Height;
        }

        _scrollOffset += step;
    }

    // ESQ takes the labels of the time bar from the header rows of the grid. When a header row reaches
    // the top of the guide, its labels roll into the time bar while the row moves up by its height.
    private void UpdateTimeBarRoll()
    {
        var scale = Configuration.Scale;
        var timeBarHeight = _theme.TimeBarHeight;
        var rowTop = 0;

        _incomingHeaderStartTime = null;

        foreach (var row in _rows)
        {
            if (rowTop > _scrollOffset)
                break;

            if (row.HeaderStartTime.HasValue)
            {
                var progress = (_scrollOffset - rowTop) / (float)scale;

                if (progress >= timeBarHeight)
                {
                    if (_timeBarLabelsStartTime != row.HeaderStartTime)
                        _logger.LogInformation("Time bar labels rolled to {Time:h:mm tt} at {Seconds:0.00} s",
                            row.HeaderStartTime, GuideTime.TotalSeconds);

                    _timeBarLabelsStartTime = row.HeaderStartTime;
                }
                else
                {
                    _incomingHeaderStartTime = row.HeaderStartTime;
                    _timeBarRollProgress = progress;
                }
            }

            rowTop += row.Height;
        }
    }

    private bool TryGetNextListing(out IListing listing)
    {
        if (_pendingListings.Count == 0 && _listingsLoader != null && _listingsLoader.TryTake(out var listings))
        {
            foreach (var loadedListing in listings)
                _pendingListings.Enqueue(loadedListing);
        }

        // Start the next load before the listings run out, so it is ready in time.
        if (_pendingListings.Count <= ListingsLoadThreshold)
            _listingsLoader?.Request();

        if (_pendingListings.TryDequeue(out listing!))
            return true;

        // No listings could be loaded. Until a load succeeds, show what ESQ shows with no listings:
        // the time header, the date, and the stand-by message (ER007), again and again.
        if (_listingsLoader?.LastLoadFailed == true)
        {
            var now = Clock.Now;
            listing = (_standByCycleIndex++ % 3) switch
            {
                0 => new TimeBarListing(Time.ClampToNextHalfHourIfTenMinutesAway(now)),
                1 => new DateBannerListing(now.Date),
                _ => new StandByListing()
            };
            return true;
        }

        return false;
    }

    private GuideRow? TryGenerateNextRow()
    {
        if (!TryGetNextListing(out var listing))
            return null;

        try
        {
            var generatedRow = _theme.GenerateRow(listing);
            return new GuideRow(generatedRow.Texture, generatedRow.ScrollPause,
                (listing as TimeBarListing)?.StartTime);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unable to make a row for a {Listing}", listing.GetType().Name);
            return null;
        }
    }

    // Make one row texture per frame ahead of time, so that a frame seldom has to make a row
    // that the guide needs at once.
    private void PrepareNextRow()
    {
        if (_readyRows.Count >= ReadyRowsTarget)
            return;

        var row = TryGenerateNextRow();
        if (row != null)
            _readyRows.Enqueue(row);
    }

    // Add rows to the queue until they fill the guide, plus one row below it for the scroll.
    // Use the rows that were made ahead of time first.
    private void FillRowQueue(int guideHeight)
    {
        var neededHeight = _scrollOffset + guideHeight +
                           _theme.StandardRowHeight * Configuration.Scale;

        while (GetQueueHeight() < neededHeight)
        {
            var row = _readyRows.TryDequeue(out var readyRow) ? readyRow : TryGenerateNextRow();
            if (row == null)
                break;

            _rows.Enqueue(row);
        }
    }

    // Draw the visible part of each row directly to the window.
    private void DrawRows(float guideY, int guideHeight, int screenWidth)
    {
        var rowTop = -_scrollOffset;

        foreach (var row in _rows)
        {
            if (rowTop >= guideHeight)
                break;

            var rowBottom = rowTop + row.Height;
            if (rowBottom > 0)
            {
                var visibleTop = Math.Max(rowTop, 0);
                var visibleBottom = Math.Min(rowBottom, guideHeight);
                var width = row.Texture.Size.w;

                var srcRect = new SDL.FRect
                {
                    X = 0,
                    Y = visibleTop - rowTop,
                    W = width,
                    H = visibleBottom - visibleTop
                };

                var dstRect = new SDL.FRect
                {
                    X = Configuration.X + (screenWidth - width) / 2,
                    Y = guideY + visibleTop,
                    W = width,
                    H = visibleBottom - visibleTop
                };

                _ = SDL.RenderTexture(_renderer, row.Texture.SdlTexture, srcRect, dstRect);
            }

            rowTop = rowBottom;
        }
    }

    // Remove the rows that moved fully above the guide.
    private void RemoveRowsAboveGuide()
    {
        while (_rows.TryPeek(out var first) && first.Height <= _scrollOffset)
        {
            _logger.LogDebug("Guide adjustment: removing row texture");

            _rows.Dequeue();
            _scrollOffset -= first.Height;
            first.Dispose();
        }
    }

    // Make the FPS texture again every 30 frames.
    private void UpdateFpsTexture()
    {
        if (_fpsUpdateCountdown-- > 0 || _frameTimes.Count == 0)
            return;

        _fpsUpdateCountdown = FpsUpdateFrames;

        var fps = 1000 / _frameTimes.Average();
        _fpsTexture?.Dispose();
        _fpsTexture = CreateOverlayTextTexture($"{fps:0.00} FPS");
    }

    private void DrawFps()
    {
        if (_fpsTexture == null)
            return;

        var lineHeight = _fontManager.FontConfigurations[FiraCodeFontKey].PointSize * Configuration.Scale;
        var (width, height) = _fpsTexture.Size;
        var bottom = UsesStage ? Configuration.WindowHeight : Configuration.RenderedHeight;
        _ = SDL.RenderTexture(_renderer, _fpsTexture.SdlTexture, IntPtr.Zero,
            new SDL.FRect { X = 0, Y = bottom - lineHeight, W = width, H = height });
    }

    // Make the log textures again when a new line is logged.
    private void UpdateLogTextures()
    {
        var linesLogged = _containedLineLogger.LinesLogged;
        if (_lastLinesLoggedCount == linesLogged)
            return;

        _lastLinesLoggedCount = linesLogged;

        foreach (var texture in _logTextures)
            texture.Dispose();
        _logTextures.Clear();

        foreach (var line in _containedLineLogger.GetLines())
            _logTextures.Add(CreateOverlayTextTexture(line));
    }

    private void DrawLogs()
    {
        var lineHeight = _fontManager.FontConfigurations[FiraCodeFontKey].PointSize * Configuration.Scale;
        var y = Configuration.WindowHeight - lineHeight * LogOverlayLines;

        foreach (var texture in _logTextures)
        {
            var (width, height) = texture.Size;
            _ = SDL.RenderTexture(_renderer, texture.SdlTexture, IntPtr.Zero,
                new SDL.FRect { X = Configuration.WindowWidth - width, Y = y, W = width, H = height });
            y += lineHeight;
        }
    }

    // Make a texture of yellow text in the overlay font.
    private Texture CreateOverlayTextTexture(string text)
    {
        using var surface = new Surface(TTF.RenderTextBlended(_fontManager[FiraCodeFontKey], text, 0, Colors.Yellow));
        return new Texture(SDL.CreateTextureFromSurface(_renderer, surface.SdlSurface));
    }

    public void Dispose()
    {
        foreach (var registration in _signalRegistrations)
            registration.Dispose();

        // Stop the stream first: it asks the guide for pictures.
        _stream?.Dispose();
        _music?.Dispose();
        _listingsLoader?.Dispose();
        _ads?.Dispose();
        _stage?.Dispose();

        while (_rows.TryDequeue(out var row))
            row.Dispose();

        while (_readyRows.TryDequeue(out var readyRow))
            readyRow.Dispose();

        foreach (var texture in _logTextures)
            texture.Dispose();
        _fpsTexture?.Dispose();

        (_theme as IDisposable)?.Dispose();
        _fontManager.Dispose();

        TTF.Quit();
        SDL.DestroyRenderer(_renderer);
        if (_window != IntPtr.Zero)
            SDL.DestroyWindow(_window);
        if (_headlessSurface != IntPtr.Zero)
            SDL.DestroySurface(_headlessSurface);
        SDL.Quit();
    }
}
