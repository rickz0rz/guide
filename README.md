# Guide - The Scrolling Guide Simulator

![The Guide Channel](/Guide/assets/images/guide-channel.png)

## What is it?
This is a simulator for classic television scrolling guides. Right now, there's an implementation that closely mimics the old "Esquire" guide style you may have seen on the Prevue Guide growing up.

![Guide screenshot](/.readme/guide.png)

## How do I run it?
The guide uses .NET 9 and SDL 3. Install .NET 9, SDL 3, SDL 3 TTF (`SDL3_ttf`), and SDL 3 Image (`SDL3_image`).

**Note**: On a Mac with Homebrew, use these commands:

`brew install --cask dotnet-sdk; brew install sdl3 sdl3_image sdl3_ttf`

On macOS, the guide looks for the SDL 3 libraries in `/opt/homebrew/lib` and `/usr/local/lib`. You do not have to copy the libraries.

The guide gets its listings from a [Channels DVR](https://getchannels.com/dvr-server/) server. To start the guide, run this command from the main directory:

`dotnet run --project Guide/Guide.csproj -- --channels-dvr http://<server>:8089`

You can also set the server address in the `GUIDE_CHANNELS_DVR` environment variable.

### Options
- `--channels-dvr <address>`: The address of the Channels DVR server.
- `--screenshot <path>`: Save a PNG of the window to this path, and then quit.
- `--screenshot-delay <seconds>`: The time to wait before the screenshot. The default is 3 seconds.
- `--sample`: Show fixed sample listings, with no server. The first channels are the channels of the ESQ screenshot in the `esquire` repository.
- `--time <date and time>`: Start the clock at this time, for example `2020-11-01T15:00:22`.
- `--screenshot-count <number>`: Save this number of screenshots, and then quit. The names get a number, for example `sample-000.png`.
- `--screenshot-interval <seconds>`: The time between two screenshots of a series. The default is 0.1 seconds.
- `--aspect 4:3|16:9`: The shape of the guide. `4:3` (the default) is the shape of ESQ. `16:9` makes each column 4/3 as wide, and keeps the size of the text and the rows. See [Widescreen](#widescreen).
- `--headless`: Run without a window, until Ctrl-C or SIGTERM. Use it with `--stream`. With `--screenshot`, the screenshot is the 768 by 480 picture of ESQ. With `--aspect 16:9`, the picture is 1024 by 480.
- `--ads <directory>`: Show the images of the directory as ads in the top half of the screen. See [Ads](#ads).
- `--ad-seconds <seconds>`: The time that each ad shows. The default is 180 seconds, as on ESQ.
- `--stream <port>`: Stream the guide as a TV channel on this HTTP port. See [Stream the guide](#stream-the-guide).

The guide stops with a message if it does not know an option or if a value is wrong.

To compare the guide with ESQ, use the two options together:

`dotnet run --project Guide/Guide.csproj -- --sample --time 2020-11-01T15:00:22 --screenshot sample.png --screenshot-delay 1.2`

### Behavior
- The guide scrolls at 29.97 pixels each second, the default speed of ESQ: 2 pixels each 4 NTSC fields.
- Each cycle of the listings starts with a time header row and a date row.
- The time bar takes its labels from the time header rows. When a header row gets to the top of the guide, its labels roll into the time bar. The old labels move up and out, and the new labels come in from below. The frame of the time bar does not move.
- A tall row stops the scroll for 2 seconds when it gets to the top of the guide. A tall row has one program across the full grid, with more than 2 lines of text. The row directly after a row that stopped the scroll does not stop it.
- If the guide cannot get listings, it shows a red row with "Please Stand By for your Local Listings. ER007". It tries again every 10 seconds.

### Keys
The keys work only with a window. They do not change the picture of the stream.

- `F`: Switch between full screen and a window.
- `M`: Change the full-screen mode (scaled fill, zoomed fill, letterbox).
- `S`: Save a screenshot to the folder of the build output.
- `P`: Show or hide the frame rate.
- `L`: Show or hide the log.
- `V`: Turn vertical sync on or off.
- `T`: Turn the 30 FPS limit on or off.
- `D`: Remove the first row.
- `Q`: Quit.

### Ads
An ad is an image that shows in the top half of the screen, as the logos of ESQ. Put the images (PNG, JPEG, GIF, BMP or WebP) in a directory, and start the guide with `--ads <directory>`.

- The ads show in the order of their file names. Put a number at the start of a name to set the order, for example `01-pizza.png`.
- The first ad shows when the guide starts. Each ad shows until the next ad, as on ESQ.
- The area of an ad is 640 pixels wide and 220 rows high. The pixels of ESQ are narrower than square pixels, so the guide makes an image wider. On a TV, the image then has its correct shape. For an ad without a background, use an image with a ratio of 2.46 to 1, for example 1080 by 440 pixels.
- The colors of an ad are 12-bit colors, as on the Amiga.
- While an ad shows, the top half of the screen has the background color of the ad.

The optional file `ads.json` in the directory sets the resolution, the fit and the background of the ads. The file can have comments (`//`).

```json
{
  "defaults": {"resolution": "low", "fit": "contain", "background": "#000044"},
  "ads": {
    "01-pizza.png": {"resolution": "high"},
    "02-sale.png": {"fit": "cover"},
    "old.png": {"skip": true}
  }
}
```

| Setting | Values | What it does |
|---------|--------|--------------|
| `resolution` | `low` (default), `high` | `low` has 320 pixels in each row, for photos and color gradients. `high` has 640 pixels in each row, for small text and thin lines. |
| `fit` | `contain` (default), `cover`, `stretch` | `contain` shows all the image, and the background fills the rest. `cover` fills all the area, and cuts the edges of the image. `stretch` fills all the area, and changes the shape of the image. |
| `background` | a color, for example `#000044` | The color around the image and behind its transparent pixels. The default is the navy of the logos of Prevue. |
| `skip` | `true` | Leave the file out. |

### Widescreen
With `--aspect 16:9`, the guide is for a 16:9 TV:

- Each column is 4/3 as wide as on ESQ. The channel column is 192 pixels wide, the first two program columns are 229 pixels wide, and the last column is 277 pixels wide.
- The text, the arrows, the bevels and the height of the rows do not change. A wide column holds more text before the text wraps.
- The ads stay 640 pixels wide, in the center of the grid.
- The window is 947 by 436 pixels. The stage is 1024 by 480 pixels. The stream is 854 by 480 pixels: 432 rows of the area of a TV in a 768 by 432 area, with black borders.

`dotnet run --project Guide/Guide.csproj -- --aspect 16:9 --sample`

### Stream the guide
The guide can stream its picture as a live HLS video, for example as a custom channel of Channels DVR. The stream needs ffmpeg on the `PATH`. On a Mac with Homebrew, use `brew install ffmpeg`.

`dotnet run --project Guide/Guide.csproj -- --headless --stream 8091 --stream-filter composite,scanlines --stream-audio ~/Music/guide --ads ~/guide-ads`

- `http://<this host>:8091/stream.m3u8` is the stream.
- `http://<this host>:8091/channels.m3u` is a playlist of one channel. In Channels DVR, add it as a custom channel source of the type M3U playlist.
- The stream is 640 by 480 pixels, at 29.97 pictures each second, with H.264 video and AAC sound. With `--aspect 16:9`, the stream is 854 by 480 pixels.
- The stream shows the part of the picture of ESQ that a TV of the time showed. A TV hid about 5% of the picture at each edge. So the stream shows 432 of the 480 rows, and the 4:3 width of those rows (672 of 768 pixels). Each row stays one row of the stream. The area becomes 576 by 432 pixels in the middle of the 640 by 480 picture, with black borders.
- In headless mode, the stream sets the clock of the guide. The guide moves 1 pixel in each picture of the stream, so the scroll is smooth.
- The first segment of the stream comes about 4 seconds after the start.
- On macOS, the stream encodes with VideoToolbox, the video hardware of the Mac. If VideoToolbox does not work, the stream uses libx264.
- With a window, the window shows the picture of the stream without the filter.

The stream uses the method of the stream of the `esquire` repository. These options change the stream:

- `--stream-name <name>`: The name of the channel in `channels.m3u`. The default is `Guide`.
- `--stream-filter <filters>`: Make the picture look like the picture of an old TV. Put a comma between two filters. `composite` gives the colors of an NTSC composite signal: colors bleed into their neighbors, and fine detail becomes rainbow colors that crawl. `scanlines[=<strength>]` makes every second row darker. The strength is from 0 (no change) to 1 (black), and the default is 0.5. `none` is no filter, the default.
- `--stream-crop tv|full`: `tv` (the default) shows the area of a TV. `full` shows all the 768 by 480 picture (1024 by 480 with `--aspect 16:9`).
- `--stream-crop-shift <pixels>`: Move the area of a TV to the right (or to the left with a negative number).
- `--stream-audio <path>`: Play music in the stream: an M3U playlist, a text file with one audio file on each line, or a directory of audio files. The files play in a loop. A file that does not play leaves the loop. The music plays only in the stream, not on the speakers of the computer.
- `--stream-audio-gap <seconds>`: Put silence between two songs. The default is 0.
- `--stream-encoder auto|hardware|software`: Choose the video encoder. The default is `auto`.
- `--stream-codec h264|hevc`: The video codec. The default is `h264`.
- `--stream-ffmpeg-filter <graph>`: An ffmpeg filter graph for the picture, after the crop. For example, `eq=saturation=1.3` gives more saturated colors.

The HTTP port of the stream also controls the stream while it runs:

| Request | Result |
|---|---|
| `GET /filter`, `POST /filter` | Give or change the filter, for example `{"filter": "composite,scanlines=0.4"}`. |
| `GET /music` | Give the current song, the queue and the settings. |
| `POST /music` | Change the settings, for example `{"loop": true, "volume": 0.5, "gap": 2}`. |
| `POST /music/queue` | Add a song, or an array of songs: `{"source": "/music/song.mp3"}`. With `"next": true`, the song plays next. |
| `POST /music/next` | Start the next song. |
| `POST /music/stop` | Remove all the songs, and stop the current song. |
| `DELETE /music/queue[/<id>]` | Remove all the songs from the queue, or one song. |
| `GET /ads` | Give the current ad, the time to the next ad, and the names of the ads. |
| `POST /ads/next` | Show the next ad now. |
| `POST /ads/show` | Show an ad now: `{"name": "01-pizza"}`. |
| `POST /ads/clear` | Remove the ad. The next ad shows after `--ad-seconds`. |

A `POST` without data needs `-d ''` in curl, for example `curl -X POST -d '' http://localhost:8091/music/next`.

Anyone who can connect to the port can control the stream and play any audio file that the guide can read. Use the stream only on a network that you trust.

## Tests
To run the tests, use this command:

`dotnet test Guide.sln`

## Contributing?
Make an issue or a PR. I don't have as much time to work on this as I'd like, so I'm going at a glacial pace right now. Any help would be appreciated! Admittedly, this started off as a proof of concept so the code is pretty messy in some areas, the comments may not make much sense, there's graphical glitches and features definitely missing, and it's hella unoptimized.

## Todo:
- Background colors: Light blue and red support for premium channels
- Look at the imgui implementation in the dynamictextures branch, maybe bring some of that in
- Animated ads and video ads for the top half of the screen
- Play the music of the stream on the speakers of the computer
- The banner between the rows of the grid, and a genlock video behind the guide, as in the `esquire` repository
- Additional listings providers to create rows for things like "now showing" on media servers, etc.
- Super stretch goal: emscripten build

## Notes
This uses the [PrevueGrid font](https://ariweinstein.com/prevue/viewtopic.php?t=449) from @RudyValencia
