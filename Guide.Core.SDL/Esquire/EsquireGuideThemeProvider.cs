using System.Globalization;
using System.Runtime.InteropServices;
using Guide.Core.Model.Listings;
using Guide.Core.Model.Listings.Channel;
using Guide.Core.SDL.Wrappers;
using Guide.Core.Utilities;
using Microsoft.Extensions.Logging;

namespace Guide.Core.SDL.Esquire;

public class EsquireGuideThemeProvider : IGuideThemeProvider, IDisposable
{
    private const string EsquireGuideFontName = "PrevueGrid";

    // The widths of the columns of ESQ. The last column is wider than the other program columns.
    private const int EsqChannelColumnWidth = 144;
    private const int EsqProgramColumnWidth = 172;
    private const int EsqLastColumnExtraWidth = 36;

    // A wide guide makes the columns 4 / 3 as wide: the width of a 16:9 picture divided by the width of a 4:3
    // picture with the same height. All other sizes (text, arrows, bevels, rows) do not change.
    private const double WideColumnScale = 4.0 / 3;

    // The background on each side of the grid.
    private const int CanvasMargin = 10;
    private const int SingleArrowWidth = 16;
    private const int DoubleArrowWidth = 24;
    private const int BevelMargin = Frame.BevelSize + 1;

    // Text positions from the ESQ source (PrevueC.font 25: the height is 25 and the baseline is 19).
    // Each y is the top of the font: the baseline less 19.
    private const int FontHeight = 25;
    private const int FontBaseline = 19;
    private const int TextLineHeight = FontHeight - 1;
    private const int ExtraLineSpacing = 28;
    private const int FullRowMaximumLines = 20;
    private const int FirstLineTop = 24 - FontBaseline;
    private const int CellTextLeft = 6;
    // Measured on ESQ: the left edges of the right arrows are 25 and 31 pixels to the left of the end of 3 program
    // columns of standard width (x = 635 and 629). The top of all arrows in a cell is at 6.
    private const int SingleRightArrowInset = 25;
    private const int DoubleRightArrowInset = 31;
    private const int ArrowTop = 6;
    private const int ChannelNumberTop = 24 - FontBaseline;
    private const int CallSignTop = 48 - FontBaseline;
    private const int HeaderTextTop = 25 - FontBaseline;
    // ESQ formats the clock at x = 44, that is, 46 pixels to the left of the center of the channel text.
    private const int ClockCenterOffset = 46;

    // The source centers the labels in 172 pixels and adds 2. The screenshot of ESQ shows them
    // 5 pixels more to the right, so use the measured value.
    private const int HeaderLabelOffset = 7;

    // The offset from the top-left of the ESQ font to the origin of the texture of our TrueType text.
    // Measured on screenshots against ESQ (docs/prevue-guide.png in the esquire repository).
    private const float FontOriginX = -1;
    private const float FontOriginY = 0;
    private const int TextShadowOverhang = 2;

    // ESQ stops the scroll for 2 seconds (120 fields) when a tall row reaches the top of the grid.
    private static readonly TimeSpan TallRowScrollPause = TimeSpan.FromSeconds(2);

    private const string StandByMessage = "Please Stand By for your Local Listings.  ER007";
    private const int StandByMessageLeft = 36;
    private const int StandByMessageMargin = 12;

    public int GuideHeight => 172;
    public int TimeBarGap => 2;

    // ESQ scrolls 1 line (2 pixels here) every 4 fields at the default speed (3). NTSC has 60000 / 1001 fields
    // each second, so the speed is 29.97 pixels each second: 1 pixel for each picture of a 29.97 FPS stream.
    public double ScrollPixelsPerSecond => 2 * (60000 / 1001.0) / 4;
    public int StandardRowHeight => 56;
    public int TimeBarHeight => 34;
    public int GridWidth => ChannelColumnWidth + ProgramColumnWidths.Sum();

    private readonly GuideAspect _aspect;
    private int ChannelColumnWidth { get; }
    private int StandardColumnWidth { get; }
    private int[] ProgramColumnWidths { get; }

    // ESQ centers the channel number and the call sign on x = 90 of the 144 pixels of the channel column.
    private int ChannelTextCenter => ChannelColumnWidth * 5 / 8;
    private int ClockLeft => ChannelTextCenter - ClockCenterOffset;

    // The end of 3 program columns of standard width. ESQ wraps the text of a full row at this width.
    private int ProgramsTextRight => ChannelColumnWidth + ProgramColumnWidths.Length * StandardColumnWidth;
    private int SingleRightArrowX => ProgramsTextRight - SingleRightArrowInset;
    private int DoubleRightArrowX => ProgramsTextRight - DoubleRightArrowInset;

    // ESQ centers the stand-by message in the 624 pixels that start at x = 36, and cuts it at 612 pixels.
    private int StandByMessageAreaWidth => ProgramsTextRight - StandByMessageLeft;
    private int StandByMessageMaximumWidth => StandByMessageAreaWidth - StandByMessageMargin;

    private nint _renderer;

    private readonly ILogger _logger;
    private readonly FontManager _fontManager;
    private readonly FontSizeManager _fontSizeManager;

    private Texture? _timeBarFrameTexture;
    private readonly Dictionary<DateTime, Texture> _timeBarLabelsTextures = new();
    private Texture? _clockTexture;
    private string? _clockText;

    public EsquireGuideThemeProvider(ILogger logger, GuideAspect aspect = GuideAspect.Standard)
    {
        _logger = logger;
        _aspect = aspect;

        var scale = aspect == GuideAspect.Wide ? WideColumnScale : 1;
        int Widen(int width) => (int)Math.Round(width * scale);
        ChannelColumnWidth = Widen(EsqChannelColumnWidth);
        StandardColumnWidth = Widen(EsqProgramColumnWidth);
        ProgramColumnWidths =
            [StandardColumnWidth, StandardColumnWidth, StandardColumnWidth + Widen(EsqLastColumnExtraWidth)];

        _fontManager = new FontManager(logger);
        _fontSizeManager = new FontSizeManager(_fontManager[EsquireGuideFontName]);
    }

    public void SetRenderer(nint renderer)
    {
        _renderer = renderer;
    }

    public SDL3.SDL.Color DefaultGuideBackground => Colors.Blue51;
    public int DefaultWindowWidth => GridWidth + 2 * CanvasMargin;
    public int DefaultWindowHeight => 436;
    public FullscreenMode DefaultFullscreenMode => FullscreenMode.Letterbox;

    // Measured on ESQ (docs/prevue-ads.png in the esquire repository): a logo is 640 pixels wide and 220 rows high.
    // Its top is 24 rows from the top of the screen, and its center is the center of the grid. A wide guide does not
    // make the logo wider.
    public SDL3.SDL.Rect AdArea => new() { X = (DefaultWindowWidth - 640) / 2, Y = 6, W = 640, H = 220 };

    // The Amiga picture of ESQ is 768 by 480 pixels. The time bar of ESQ starts at (66, 246), and the time bar of the
    // canvas starts at (10, 228), so the canvas starts at (56, 18). A TV shows 432 of the 480 rows, and the 4:3
    // width of those rows (672 pixels, because a pixel is 22 / 26 of a square pixel). The center of that area is
    // 34 pixels to the left of the center of a standard screen, as in the stream of the esquire repository.
    //
    // The wide picture is 4 / 3 as wide (1024 pixels), and the area that a TV shows is 4 / 3 as wide (896 pixels). As
    // in the 4:3 picture, the area starts 2 pixels to the left of the grid, and the canvas starts 10 pixels to the left
    // of the grid.
    public TvPicture TvPicture => _aspect == GuideAspect.Wide
        ? new(1024, 480, 76, 18, 84, 30, 896, 432, 16.0 / 9)
        : new(768, 480, 56, 18, 64, 30, 672, 432, 4.0 / 3);

    private string GetLineText(Program program)
    {
        var titleValue = program.Title;

        var title = program.IsMovie
            ? titleValue.Split("\"", StringSplitOptions.RemoveEmptyEntries).First().Split("(").First().Trim()
                .Replace("%", "%%")
            : titleValue.Replace("%", "%%");

        var description = program.Description.Replace("%", "%%");

        if (!string.IsNullOrWhiteSpace(description))
        {
            description += " ";
        }

        var rating = !string.IsNullOrWhiteSpace(program.Rating) ? $"%{program.Rating.Replace("-", "")}% " : "";
        var stereo = program.IsStereo ? "%STEREO% " : string.Empty;
        var closedCaptioning = program.IsClosedCaptioned ? "%CC% " : string.Empty;

        var extraString = program.IsMovie
            ? $"{rating}({program.Year}) {description}{stereo}{closedCaptioning}"
            : $"{rating}{stereo}{closedCaptioning}".Trim();
        extraString = string.IsNullOrWhiteSpace(extraString) ? string.Empty : $" {extraString}".TrimEnd();

        var generatedDescription = program.IsMovie
            ? $"\"{title.Trim()}\" {extraString}"
            : $"{title.Trim()} {extraString}";

        return Font.FormatWithFontTokens(generatedDescription);
    }

    public GeneratedRow GenerateRow(IListing listing) => listing switch
    {
        ChannelListing channelListing => GenerateChannelRow(channelListing),
        TimeBarListing timeBarListing => new GeneratedRow(GenerateTimeBarTexture(timeBarListing.StartTime), TimeSpan.Zero),
        ImageListing imageListing => new GeneratedRow(GenerateImageListing(imageListing), TimeSpan.Zero),
        StandByListing => new GeneratedRow(GenerateStandByTexture(), TimeSpan.Zero),
        DateBannerListing dateBannerListing => new GeneratedRow(GenerateDateBannerTexture(dateBannerListing), TimeSpan.Zero),
        _ => throw new NotImplementedException(listing.GetType().Name)
    };

    public void ClearCachedTextures()
    {
        _timeBarFrameTexture?.Dispose();
        _timeBarFrameTexture = null;
        foreach (var texture in _timeBarLabelsTextures.Values)
            texture.Dispose();
        _timeBarLabelsTextures.Clear();
        _clockTexture?.Dispose();
        _clockTexture = null;
    }

    // A program that fits in the grid: the columns it fills and the text to show.
    private record ProgramCell(
        int FirstColumn,
        int LastColumn,
        ArrowType LeftArrow,
        ArrowType RightArrow,
        List<string> TextLines)
    {
        public int LeftMargin => ArrowWidth(LeftArrow);
        public int RightMargin => ArrowWidth(RightArrow);
        public int ColumnCount => LastColumn - FirstColumn + 1;

        private static int ArrowWidth(ArrowType arrowType) => arrowType switch
        {
            ArrowType.Single => SingleArrowWidth,
            ArrowType.Double => DoubleArrowWidth,
            _ => 0
        };
    }

    private int ColumnX(int column) => ChannelColumnWidth + ProgramColumnWidths.Take(column).Sum();

    private int ColumnsWidth(int firstColumn, int lastColumn) =>
        ProgramColumnWidths.Skip(firstColumn).Take(lastColumn - firstColumn + 1).Sum();

    private static ArrowType GetArrow(TimeSpan timeOutsideGrid) => timeOutsideGrid.TotalMinutes switch
    {
        > 30 => ArrowType.Double,
        > 0 => ArrowType.Single,
        _ => ArrowType.None
    };

    // The height of a row with this number of text lines.
    private int GetRowHeight(int lines) => lines <= 2 ? StandardRowHeight : lines * ExtraLineSpacing;

    // The font top of a line of a program cell. ESQ puts the baselines of a two-line cell at 24 and 48.
    // In a cell with more lines, the second baseline is at 50, and the line after it at 28 * line + 22.
    // The last of these lines is 2 pixels higher.
    private static int GetLineTop(int line, int lineCount)
    {
        if (line == 0)
            return FirstLineTop;

        if (lineCount <= 2)
            return FirstLineTop + TextLineHeight;

        if (line == 1)
            return FirstLineTop + TextLineHeight + 2;

        var baseline = ExtraLineSpacing * line + (line == lineCount - 1 ? 20 : 22);
        return baseline - FontBaseline;
    }

    private List<ProgramCell> GetProgramCells(ChannelListing channelListing)
    {
        var gridStartTime = channelListing.FirstColumnStartTime;
        var gridEndTime = gridStartTime.AddMinutes(30 * ProgramColumnWidths.Length);
        var lastColumn = ProgramColumnWidths.Length - 1;

        var cells = new List<ProgramCell>();
        var nextFreeColumn = 0;

        foreach (var program in channelListing.Programs.OrderBy(p => p.StartTime))
        {
            if (program.EndTime <= gridStartTime || program.StartTime >= gridEndTime)
                continue;

            var firstColumn = Math.Clamp((int)Math.Floor((program.StartTime - gridStartTime).TotalMinutes / 30), 0, lastColumn);
            var lastProgramColumn = (int)Math.Ceiling((program.EndTime - gridStartTime).TotalMinutes / 30) - 1;
            lastProgramColumn = Math.Clamp(lastProgramColumn, firstColumn, lastColumn);

            // Show only the first program that starts in a half hour.
            if (firstColumn < nextFreeColumn)
                continue;

            var leftArrow = GetArrow(gridStartTime - program.StartTime);
            var rightArrow = GetArrow(program.EndTime - gridEndTime);

            var cell = new ProgramCell(firstColumn, lastProgramColumn, leftArrow, rightArrow, []);

            // ESQ wraps the text at the width of a standard column (172 pixels) per column, less 12. On the first
            // two lines, the arrows also take space. Only a program that fills all the columns can have more than
            // 2 lines.
            var wrapWidth = StandardColumnWidth * cell.ColumnCount - 12;

            // The outline and the shadow of our TrueType text go 2 pixels past the advance of the
            // last letter. Keep that space before a right arrow, so the text does not touch it.
            if (rightArrow != ArrowType.None)
                wrapWidth -= TextShadowOverhang;
            var maximumLines = cell.ColumnCount == ProgramColumnWidths.Length ? FullRowMaximumLines : 2;
            var textLines = GetTextLines(cell.LeftMargin, cell.RightMargin, wrapWidth, GetLineText(program));

            cells.Add(cell with { TextLines = textLines.Take(maximumLines).ToList() });
            nextFreeColumn = lastProgramColumn + 1;
        }

        return cells;
    }

    private GeneratedRow GenerateChannelRow(ChannelListing channelListing)
    {
        var cells = GetProgramCells(channelListing);

        var lines = cells.Count > 0 ? cells.Max(cell => cell.TextLines.Count) : 0;
        var rowHeight = GetRowHeight(lines);

        var rowTexture = new Texture(_renderer, GridWidth, rowHeight);

        using (_ = new RenderingTarget(_renderer, rowTexture))
        {
            _ = InternalSDL3.SetRenderDrawColor(_renderer, Colors.Blue85);
            _ = SDL3.SDL.RenderClear(_renderer);

            DrawCenteredText(channelListing.ChannelNumber, Colors.Yellow, ChannelTextCenter, ChannelNumberTop,
                ChannelColumnWidth);
            DrawCenteredText(channelListing.CallSign, Colors.Yellow, ChannelTextCenter, CallSignTop,
                ChannelColumnWidth);
            Frame.DrawBevel(_renderer, new SDL3.SDL.Rect { X = 0, Y = 0, W = ChannelColumnWidth, H = rowHeight });

            // Draw an empty cell for each half hour that has no program.
            for (var column = 0; column < ProgramColumnWidths.Length; column++)
            {
                if (cells.Any(cell => column >= cell.FirstColumn && column <= cell.LastColumn))
                    continue;

                Frame.DrawBevel(_renderer, new SDL3.SDL.Rect
                {
                    X = ColumnX(column), Y = 0, W = ProgramColumnWidths[column], H = rowHeight
                });
            }

            foreach (var cell in cells)
                DrawProgramCell(cell, rowHeight);
        }

        // Measured on ESQ: the scroll stops for a row that is taller than a standard row, that is, a program
        // across the full grid with more than 2 lines (usually a movie, sometimes a sports event).
        var scrollPause = lines > 2 ? TallRowScrollPause : TimeSpan.Zero;
        return new GeneratedRow(rowTexture, scrollPause);
    }

    // Draw a program cell on the row: the arrows, the text and the bevel. The text cannot go outside the cell.
    private void DrawProgramCell(ProgramCell cell, int rowHeight)
    {
        var width = ColumnsWidth(cell.FirstColumn, cell.LastColumn);

        using var _ = new RenderingViewport(_renderer, ColumnX(cell.FirstColumn), 0, width, rowHeight);

        if (cell.LeftArrow != ArrowType.None)
            DrawArrow(cell.LeftArrow, pointsRight: false, CellTextLeft);

        // ESQ puts the right arrows at fixed places in the grid, not at the right edge of the cell.
        if (cell.RightArrow != ArrowType.None)
        {
            var arrowX = cell.RightArrow == ArrowType.Double ? DoubleRightArrowX : SingleRightArrowX;
            DrawArrow(cell.RightArrow, pointsRight: true, arrowX - ColumnX(cell.FirstColumn));
        }

        for (var line = 0; line < cell.TextLines.Count; line++)
        {
            // The arrows are only as tall as the first two lines.
            var leftMargin = line < 2 ? cell.LeftMargin : 0;
            DrawText(cell.TextLines[line], Colors.Gray170, CellTextLeft + leftMargin,
                GetLineTop(line, cell.TextLines.Count));
        }

        Frame.DrawBevel(_renderer, new SDL3.SDL.Rect { X = 0, Y = 0, W = width, H = rowHeight });
    }

    public void PrepareTimeBar(DateTime now, IReadOnlyCollection<DateTime> labelsStartTimes)
    {
        _timeBarFrameTexture ??= GenerateTimeBarTexture(null);

        // Keep only the labels that the time bar can show soon.
        foreach (var startTime in _timeBarLabelsTextures.Keys.Where(time => !labelsStartTimes.Contains(time)).ToList())
        {
            _timeBarLabelsTextures[startTime].Dispose();
            _timeBarLabelsTextures.Remove(startTime);
        }

        foreach (var startTime in labelsStartTimes)
            GetTimeBarLabelsTexture(startTime);

        PrepareClock(now);
    }

    // Draw the time bar with its clock. The labels show the times of the last header row that reached
    // the top of the guide. While the next header row passes the top, ESQ rolls its labels in: in each
    // box, the old labels move up and out and the new labels come in from below. The frame does not move.
    public void DrawTimeBar(float x, float y, DateTime labelsStartTime, DateTime? incomingStartTime, float rollProgress)
    {
        DrawTexture(_timeBarFrameTexture, x, y);

        var roll = incomingStartTime.HasValue ? Math.Clamp(rollProgress, 0, TimeBarHeight) : 0;
        DrawTimeBarLabels(x, y, labelsStartTime, -roll);

        if (incomingStartTime.HasValue)
            DrawTimeBarLabels(x, y, incomingStartTime.Value, TimeBarHeight - roll);

        DrawTexture(_clockTexture, x, y);
    }

    // Draw a whole texture at a position in pixels.
    private void DrawTexture(Texture? texture, float x, float y)
    {
        if (texture == null)
            return;

        var destination = new SDL3.SDL.FRect { X = x, Y = y, W = texture.Size.w, H = texture.Size.h };
        _ = SDL3.SDL.RenderTexture(_renderer, texture.SdlTexture, IntPtr.Zero, destination);
    }

    // Draw the labels moved down by an offset (unscaled), clipped to the inside of each box.
    // PrepareTimeBar makes the labels texture. If it did not, make it now, later in the frame.
    private void DrawTimeBarLabels(float x, float y, DateTime startTime, float offset)
    {
        var labels = GetTimeBarLabelsTexture(startTime);
        var scale = Configuration.Scale;

        for (var column = 0; column < ProgramColumnWidths.Length; column++)
        {
            // The inside of the box, in the coordinates of the time bar.
            float insideX = ColumnX(column) + Frame.BevelSize;
            float insideWidth = ProgramColumnWidths[column] - 2 * Frame.BevelSize;
            float insideTop = Frame.BevelSize;
            float insideBottom = TimeBarHeight - Frame.BevelSize;

            // The part of the labels texture that lands inside the box.
            var sourceTop = Math.Max(insideTop - offset, 0);
            var sourceBottom = Math.Min(insideBottom - offset, TimeBarHeight);
            if (sourceBottom <= sourceTop)
                continue;

            var source = new SDL3.SDL.FRect
            {
                X = insideX * scale, Y = sourceTop * scale, W = insideWidth * scale, H = (sourceBottom - sourceTop) * scale
            };
            var destination = new SDL3.SDL.FRect
            {
                X = x + insideX * scale, Y = y + (sourceTop + offset) * scale, W = source.W, H = source.H
            };

            _ = SDL3.SDL.RenderTexture(_renderer, labels.SdlTexture, source, destination);
        }
    }

    private Texture GetTimeBarLabelsTexture(DateTime startTime)
    {
        if (_timeBarLabelsTextures.TryGetValue(startTime, out var texture))
            return texture;

        texture = new Texture(_renderer, GridWidth, TimeBarHeight);
        using (_ = new RenderingTarget(_renderer, texture))
        {
            _ = InternalSDL3.SetRenderDrawColor(_renderer, Colors.Transparent);
            _ = SDL3.SDL.RenderClear(_renderer);
            DrawHeaderLabels(startTime);
        }

        _timeBarLabelsTextures[startTime] = texture;
        return texture;
    }

    // Make the clock texture again when the time on the clock changes.
    private void PrepareClock(DateTime now)
    {
        // ESQ formats the clock with "%2d:%02d:%02d". A one-digit hour has a space before it.
        var hour = now.Hour % 12 == 0 ? 12 : now.Hour % 12;
        var clockText = $"{hour}:{now:mm}:{now:ss}";
        if (_clockTexture != null && _clockText == clockText)
            return;

        _clockTexture?.Dispose();
        _clockTexture = new Texture(_renderer, ChannelColumnWidth, TimeBarHeight);

        using (_ = new RenderingTarget(_renderer, _clockTexture))
        {
            _ = InternalSDL3.SetRenderDrawColor(_renderer, Colors.Transparent);
            _ = SDL3.SDL.RenderClear(_renderer);

            var padding = hour < 10 ? _fontSizeManager[' '].width : 0;
            DrawText(clockText, Colors.Gray170, ClockLeft + padding, HeaderTextTop);
        }

        _clockText = clockText;
    }

    // The header row: the frame and, with a start time, the half-hour labels. The clock box is empty.
    // ESQ scrolls this row in the grid. The time bar uses the frame without labels.
    private Texture GenerateTimeBarTexture(DateTime? firstColumnStartTime)
    {
        var timeBarTexture = new Texture(_renderer, GridWidth, TimeBarHeight);

        using (_ = new RenderingTarget(_renderer, timeBarTexture))
        {
            _ = InternalSDL3.SetRenderDrawColor(_renderer, Colors.Blue136);
            _ = SDL3.SDL.RenderClear(_renderer);

            if (firstColumnStartTime.HasValue)
                DrawHeaderLabels(firstColumnStartTime.Value);

            Frame.DrawBevel(_renderer, new SDL3.SDL.Rect { X = 0, Y = 0, W = ChannelColumnWidth, H = TimeBarHeight });

            for (var column = 0; column < ProgramColumnWidths.Length; column++)
            {
                Frame.DrawBevel(_renderer,
                    new SDL3.SDL.Rect { X = ColumnX(column), Y = 0, W = ProgramColumnWidths[column], H = TimeBarHeight });
            }
        }

        return timeBarTexture;
    }

    // ESQ centers each label in a standard column (172 pixels), also in the last column, which is wider.
    private void DrawHeaderLabels(DateTime firstColumnStartTime)
    {
        for (var column = 0; column < ProgramColumnWidths.Length; column++)
        {
            var label = firstColumnStartTime.AddMinutes(30 * column).ToString("h:mm tt", CultureInfo.InvariantCulture);
            var labelX = ColumnX(column) + (StandardColumnWidth - TextWidth(label)) / 2 + HeaderLabelOffset;
            DrawText(label, Colors.Yellow, labelX, HeaderTextTop);
        }
    }

    // A row with an empty channel box and the date across the program columns.
    private Texture GenerateDateBannerTexture(DateBannerListing dateBannerListing)
    {
        var rowTexture = new Texture(_renderer, GridWidth, TimeBarHeight);
        var date = dateBannerListing.Date.ToString("dddd MMMM d yyyy", CultureInfo.InvariantCulture);
        var programsWidth = StandardColumnWidth * ProgramColumnWidths.Length;

        using (_ = new RenderingTarget(_renderer, rowTexture))
        {
            _ = InternalSDL3.SetRenderDrawColor(_renderer, Colors.Blue85);
            _ = SDL3.SDL.RenderClear(_renderer);

            // Measured on ESQ: the date is centered in 3 standard columns (3 * 172 pixels), with no offset.
            DrawText(date, Colors.Yellow, ChannelColumnWidth + (programsWidth - TextWidth(date)) / 2f, HeaderTextTop);

            Frame.DrawBevel(_renderer, new SDL3.SDL.Rect { X = 0, Y = 0, W = ChannelColumnWidth, H = TimeBarHeight });
            Frame.DrawBevel(_renderer,
                new SDL3.SDL.Rect { X = ChannelColumnWidth, Y = 0, W = GridWidth - ChannelColumnWidth, H = TimeBarHeight });
        }

        return rowTexture;
    }

    // The red gradient of the stand-by row, measured on ESQ: one color for each 2 pixels, from y = 4.
    private static readonly (byte Red, byte Blue)[] StandByGradient =
    [
        (153, 34), (153, 34), (153, 51), (170, 34), (170, 51), (187, 34), (187, 51), (204, 34),
        (204, 51), (187, 51), (187, 34), (170, 51), (170, 34), (153, 51), (153, 34), (136, 51),
        (136, 34), (119, 51), (119, 34), (102, 51), (102, 34), (85, 51), (85, 34), (85, 34)
    ];

    // ESQ (_NEWGRID_DrawAwaitingListingsMessage): one bevel frame across the full grid, with the
    // message on one line.
    private Texture GenerateStandByTexture()
    {
        var rowTexture = new Texture(_renderer, GridWidth, StandardRowHeight);

        using (_ = new RenderingTarget(_renderer, rowTexture))
        {
            _ = InternalSDL3.SetRenderDrawColor(_renderer, Colors.Blue85);
            _ = SDL3.SDL.RenderClear(_renderer);

            for (var line = 0; line < StandByGradient.Length; line++)
            {
                var (red, blue) = StandByGradient[line];
                _ = SDL3.SDL.SetRenderDrawColor(_renderer, red, 34, blue, 255);
                InternalSDL3.RenderFillRect(_renderer, new ScaledFRect
                {
                    X = 0, Y = Frame.BevelSize + 2 * line, W = GridWidth, H = 2
                });
            }

            var messageX = StandByMessageLeft + Math.Max(0, StandByMessageAreaWidth - TextWidth(StandByMessage)) / 2;
            var messageTop = (StandardRowHeight - FontHeight) / 2 - 1;
            // ESQ centers the message with the width of the full string, but its wrapped-text routine
            // draws the words with one space between them.
            var words = StandByMessage.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            DrawText(string.Join(' ', words), Colors.Gray170, messageX, messageTop, StandByMessageMaximumWidth);

            Frame.DrawBevel(_renderer, new SDL3.SDL.Rect { X = 0, Y = 0, W = GridWidth, H = StandardRowHeight });
        }
        return rowTexture;
    }

    private Texture GenerateImageListing(ImageListing imageListing)
    {
        using var openedImageTexture = new Texture(_logger, _renderer, imageListing.Filename);
        var imageTexture = new Texture(_renderer, GridWidth, (int)openedImageTexture.Size.h);

        using (_ = new RenderingTarget(_renderer, imageTexture))
        {
            _ = InternalSDL3.SetRenderDrawColor(_renderer, Colors.Blue85);
            _ = SDL3.SDL.RenderClear(_renderer);

            // Todo: If the image is bigger than the texture width, scale it down to fit. Useful for high-res images.
            // Also maybe cap the height or allow it to be capped?

            var dstRect = new SDL3.SDL.FRect
            {
                X = ((GridWidth - openedImageTexture.Size.w) / 2) * Configuration.Scale,
                Y = 0,
                W = openedImageTexture.Size.w * Configuration.Scale,
                H = openedImageTexture.Size.h * Configuration.Scale
            };

            _ = SDL3.SDL.RenderTexture(_renderer, openedImageTexture.SdlTexture, IntPtr.Zero, dstRect);
        }

        return imageTexture;
    }

    // The width of the text in unscaled pixels, as Amiga TextLength measures it (the sum of the advances).
    private int TextWidth(string text) => text.Sum(c => _fontSizeManager[c].width);

    // Draw text on the current render target. The x and y are in unscaled pixels, at the top-left of
    // the font (ESQ: the baseline less the baseline of the font). A maximum width cuts the text.
    private void DrawText(string text, SDL3.SDL.Color color, float x, float y, int? maximumWidth = null)
    {
        if (string.IsNullOrWhiteSpace(text))
            return;

        using var texture = new Texture(GenerateDropShadowText(_renderer, _fontManager[EsquireGuideFontName],
            _fontManager.GetOutlinedFont(EsquireGuideFontName), text, color));

        var width = maximumWidth.HasValue ? Math.Min(texture.Size.w, maximumWidth.Value * Configuration.Scale) : texture.Size.w;
        var source = new SDL3.SDL.FRect { X = 0, Y = 0, W = width, H = texture.Size.h };
        var destination = new SDL3.SDL.FRect
        {
            X = (x + FontOriginX) * Configuration.Scale,
            Y = (y + FontOriginY) * Configuration.Scale,
            W = width,
            H = texture.Size.h
        };

        _ = SDL3.SDL.RenderTexture(_renderer, texture.SdlTexture, source, destination);
    }

    // Draw text centered on a point. Keep it inside the area from 0 to the given width.
    private void DrawCenteredText(string text, SDL3.SDL.Color color, int center, int y, int areaWidth)
    {
        var width = TextWidth(text);
        var x = center - width / 2;
        x = Math.Min(x, areaWidth - BevelMargin - width);
        DrawText(text, color, Math.Max(x, BevelMargin), y);
    }

    private List<string> GetTextLines(int leftMargin, int rightMargin, int columnWidth, string targetString)
    {
        var currentLineLength = 0;
        var currentLineNumber = 0;
        var currentLine = string.Empty;
        var renderedLines = new List<string>();
        var lineWidth = columnWidth - leftMargin - rightMargin;

        foreach (var component in targetString.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var componentLength = TextWidth(component);
            var paddedComponentLength = (string.IsNullOrWhiteSpace(currentLine) ? 0 : _fontSizeManager[' '].width) + componentLength;

            if (currentLineLength + paddedComponentLength > lineWidth)
            {
                if (!string.IsNullOrWhiteSpace(currentLine))
                {
                    renderedLines.Add(currentLine);
                    currentLine = component;
                    currentLineLength = componentLength;

                    currentLineNumber++;
                    lineWidth = currentLineNumber >= 2
                        ? columnWidth
                        : columnWidth - leftMargin - rightMargin;
                }
                else
                {
                    // We have to split the line in the middle somewhere.
                    var componentSubLength = 0;
                    var chunk = string.Empty;

                    foreach (var targetChar in component)
                    {
                        var glyphWidth = _fontSizeManager[targetChar].width;
                        var newSubLength = componentSubLength + glyphWidth;

                        if (newSubLength > lineWidth)
                        {
                            renderedLines.Add(chunk);
                            chunk = string.Empty;
                            componentSubLength = 0;

                            currentLineNumber++;
                            lineWidth = currentLineNumber >= 2
                                ? columnWidth
                                : columnWidth - leftMargin - rightMargin;
                        }

                        chunk = $"{chunk}{targetChar}";
                        componentSubLength += glyphWidth;
                    }

                    if (!string.IsNullOrWhiteSpace(chunk))
                    {
                        var padding = string.IsNullOrWhiteSpace(currentLine) ? string.Empty : " ";
                        currentLine = $"{currentLine}{padding}{chunk}";
                        currentLineLength += componentSubLength;
                    }
                }
            }
            else
            {
                var padding = string.IsNullOrWhiteSpace(currentLine) ? string.Empty : " ";
                currentLine = $"{currentLine}{padding}{component}";
                currentLineLength += paddedComponentLength;
            }
        }

        if (!string.IsNullOrWhiteSpace(currentLine))
        {
            renderedLines.Add(currentLine);
        }

        return renderedLines;
    }

    // The arrows of ESQ, copied from a screenshot of ESQ. Each character is one pixel wide and one
    // line (2 pixels) tall: '#' fill, 'k' black, 'm' dark gray, 's' shadow, '.' nothing.
    // The left arrows are mirror images of the right arrows.
    private static readonly string[] SingleRightArrowPixels =
    [
        "k#mks...........",
        "k##mks..........",
        "k###mks.........",
        "k####mks........",
        "k#####mks.......",
        "k######mks......",
        "k#######mks.....",
        "k########mks....",
        "k#########mks...",
        "k##########mks..",
        "k###########mks.",
        "k############mks",
        "k############kk.",
        "k###########kk..",
        "k##########kk...",
        "k#########kk....",
        "k########kk.....",
        "k#######kk......",
        "k######kk.......",
        "k#####kk........",
        "k####kk.........",
        "k###kk..........",
        "k##kk..........."
    ];

    private static readonly string[] DoubleRightArrowPixels =
    [
        "k#mks...k#mks...........",
        "k##mks..k##mks..........",
        "k###mks.k###mks.........",
        "k####mksk####mks........",
        "k#####mkk#####mks.......",
        "k######mkm#####mks......",
        "k#######mkm#####mks.....",
        "k########mkm#####mks....",
        "k#########mkm#####mks...",
        "k##########mkm#####mks..",
        "k###########mkm#####mks.",
        "k############mkm#####mks",
        "k############kk######kk.",
        "k###########kk######kk..",
        "k##########kk######kk...",
        "k#########kk######kk....",
        "k########kk######kk.....",
        "k#######kk######kk......",
        "k######kk######kk.......",
        "k#####kkk#####kk........",
        "k####kk.k####kk.........",
        "k###kk..k###kk..........",
        "k##kk...k##kk..........."
    ];

    private void DrawArrow(ArrowType arrowType, bool pointsRight, int x)
    {
        var pixels = arrowType == ArrowType.Double ? DoubleRightArrowPixels : SingleRightArrowPixels;

        for (var line = 0; line < pixels.Length; line++)
        {
            var row = pointsRight ? pixels[line] : new string(pixels[line].Reverse().ToArray());

            // Draw each run of one color as one rectangle.
            var start = 0;
            while (start < row.Length)
            {
                var end = start;
                while (end < row.Length && row[end] == row[start])
                    end++;

                SDL3.SDL.Color? color = row[start] switch
                {
                    '#' => Colors.Gray170,
                    'k' => Colors.Black17,
                    'm' => Colors.Gray93,
                    's' => Colors.Shadow,
                    _ => null
                };

                if (color.HasValue)
                {
                    _ = InternalSDL3.SetRenderDrawColor(_renderer, color.Value);
                    InternalSDL3.RenderFillRect(_renderer, new ScaledFRect
                    {
                        X = x + start, Y = ArrowTop + 2 * line, W = end - start, H = 2
                    });
                }

                start = end;
            }
        }
    }

    private static IntPtr GenerateDropShadowText(IntPtr renderer, IntPtr font, IntPtr outlinedFont, string text,
        SDL3.SDL.Color fontColor)
    {
        const int horizontalOffset = 1;
        const int verticalOffset = 1;

        using var outlineSurface = new Surface(SDL3.TTF.RenderTextBlended(outlinedFont, text, 0, Colors.Black17));
        using var outlineTexture = new Texture(SDL3.SDL.CreateTextureFromSurface(renderer, outlineSurface.SdlSurface));

        using var shadowSurface = new Surface(SDL3.TTF.RenderTextBlended(font, text, 0, Colors.Black17));
        using var shadowTexture = new Texture(SDL3.SDL.CreateTextureFromSurface(renderer, shadowSurface.SdlSurface));
        using var mainSurface = new Surface(SDL3.TTF.RenderTextBlended(font, text, 0, fontColor));
        using var mainTexture = new Texture(SDL3.SDL.CreateTextureFromSurface(renderer, mainSurface.SdlSurface));

        var outlineSdlSurface = Marshal.PtrToStructure<SDL3.SDL.Surface>(outlineSurface.SdlSurface);

        // Generate a texture that's 1 * scale wider than the outline, as it's going to
        // first be used to draw the drop shadow at a 1 x 1 offset.
        var resultTexture = SDL3.SDL.CreateTexture(renderer, SDL3.SDL.PixelFormat.RGBA8888,
            SDL3.SDL.TextureAccess.Target, (outlineSdlSurface.Width + 1 * Configuration.Scale),
            outlineSdlSurface.Height + 1 * Configuration.Scale);
        _ = SDL3.SDL.SetTextureBlendMode(resultTexture, SDL3.SDL.BlendMode.Blend);

        // Switch to the texture for rendering.
        using (_ = new RenderingTarget(renderer, resultTexture))
        {
            _ = SDL3.SDL.SetRenderDrawColor(renderer, 0, 0, 0, 0);
            _ = SDL3.SDL.RenderClear(renderer);

            // Draw clock, black shadow outline
            var dstRect1 = new SDL3.SDL.FRect
                { H = outlineTexture.Size.h, W = outlineTexture.Size.w, X = horizontalOffset * Configuration.Scale, Y = verticalOffset * Configuration.Scale };
            _ = SDL3.SDL.RenderTexture(renderer, outlineTexture.SdlTexture, IntPtr.Zero, dstRect1);

            // Draw clock, black shadow main
            var dstRect2 = new SDL3.SDL.FRect
                { H = shadowTexture.Size.h, W = shadowTexture.Size.w, X = (horizontalOffset + 2) * Configuration.Scale, Y = (verticalOffset + 2) * Configuration.Scale };
            _ = SDL3.SDL.RenderTexture(renderer, shadowTexture.SdlTexture, IntPtr.Zero, dstRect2);

            // Draw clock, black outline
            var dstRect3 = new SDL3.SDL.FRect
                { H = outlineTexture.Size.h, W = outlineTexture.Size.w, X = (horizontalOffset - 1) * Configuration.Scale, Y = (verticalOffset - 1) * Configuration.Scale };
            _ = SDL3.SDL.RenderTexture(renderer, outlineTexture.SdlTexture, IntPtr.Zero, dstRect3);

            // Draw clock, main without outline
            var dstRect4 = new SDL3.SDL.FRect
                { H = mainTexture.Size.h, W = mainTexture.Size.w, X = horizontalOffset * Configuration.Scale, Y = verticalOffset * Configuration.Scale };
            _ = SDL3.SDL.RenderTexture(renderer, mainTexture.SdlTexture, IntPtr.Zero, dstRect4);
        }

        return resultTexture;
    }

    public void Dispose()
    {
        ClearCachedTextures();
        _fontSizeManager.Dispose();
        _fontManager.Dispose();
    }
}
