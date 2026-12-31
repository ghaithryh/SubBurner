# SubBurner for Chromecast

**Cast your videos with subtitles that always show up.**

Many players drop the subtitles when you cast a downloaded video to a Chromecast. SubBurner makes a copy of the video with the subtitles drawn into the picture, in a format made for casting. Your original video is never changed.

![SubBurner with three episodes loaded](docs/main.png)

## What it does

- **Burns in subtitles** from inside the video or from a separate file, including Arabic.
- **Shows you the result first.** Play a 15-second test clip from the start, middle or end before converting anything.
- **Fixes subtitles that are out of sync.** Move them earlier or later in steps of 0.1 or 1 second and watch the clip update.
- **Four subtitle sizes**, shown at their real size in the preview.
- **Whole seasons at once.** Drop in a folder, and set the subtitles or timing for every episode together.
- **Uses your graphics card** (NVIDIA or Intel) when it can, and the processor when it can't.

![The preview, with size and timing controls](docs/preview.png)

## Install

You need 64-bit Windows 10 or 11.

1. **Install FFmpeg**, the free tool that does the video work. Open Terminal and run:

   ```powershell
   winget install Gyan.FFmpeg
   ```

2. **Download `SubBurner.zip`** from the [latest release](../../releases/latest) and extract it to a folder of your own, such as one in Documents.
3. **Open `SubBurner.exe`.**

Windows may say it protected your PC, because the app isn't signed. If you downloaded it from this page and want to run it, choose **More info**, then **Run anyway**. You can also [build it yourself](#build-it-yourself).

## Use it

1. Drop in a video, several videos or a folder.
2. Choose the subtitles for each one. **Use for all** copies your choice to the others.
3. Press **Start**, **Middle** or **End** to watch a test clip. Click the small TV for a bigger preview.
4. Change the size or timing if you need to.
5. Press **Convert**. The copies go to `TV Ready` on your Desktop unless you choose another folder.

Then cast the copy with whatever you normally use. You don't need to turn on subtitles there, because they are part of the picture.

![Converting a season](docs/converting.png)

## Good to know

- **Videos:** mkv, mp4, m4v, avi, mov, webm, ts, m2ts and wmv. **Subtitle files:** srt, ass, ssa and vtt. Picture-based Blu-ray subtitles inside a video work too.
- **The copy** is an mp4 with H.264 video, up to 1080p, and stereo AAC sound. 4K becomes 1080p, and surround sound becomes stereo.
- **Burned-in subtitles can't be turned off** in the copy, so keep your original.
- **Timing changes move every line by the same amount.** They can't fix subtitles that drift further off as the video goes on.
- **Speed:** a 52-minute 1080p episode took about 6 minutes on a laptop with an RTX 3050.
- **It works offline.** The app has no accounts, ads or tracking.

## Not tested yet

SubBurner is new and has only been tested on one Windows 11 laptop with an NVIDIA graphics card. These should work, but haven't been checked:

- Windows 10
- Converting with Intel graphics or the processor only
- Videos stored only in iCloud, which have to download first

If something goes wrong, please [open an issue](../../issues) and say which Windows version and graphics card you have.

## Build it yourself

There is nothing extra to install. The build uses the C# compiler that comes with Windows.

```powershell
powershell -ExecutionPolicy Bypass -File source\build.ps1
```

This makes `SubBurner.exe` in the main folder. To put it in your user folder with Desktop and Start menu shortcuts, run:

```powershell
powershell -ExecutionPolicy Bypass -File source\install.ps1
```

| File | What it is |
|---|---|
| `source/Engine.cs` | Reads videos and converts them with FFmpeg |
| `source/App.cs` | The window and everything in it |
| `source/Window.xaml` | The layout and colours |

## Licence

[MIT](LICENSE). FFmpeg is a separate project with its own licence and is not included here.

Only convert videos you have the right to copy.
