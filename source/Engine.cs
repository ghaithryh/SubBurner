// The converting part of SubBurner. No window code in here.
// It makes a copy of a video with the subtitles drawn into the picture, in a format every
// Chromecast plays (H.264 + stereo AAC in .mp4). Originals are only ever read.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

namespace TvConverter
{
    public enum TrackKind { None, File, Text, Image, Audio }

    public class Track
    {
        public TrackKind Kind;
        public int Index = -1;          // stream number inside the video
        public string Codec = "";
        public string FilePath;         // only for separate subtitle files
        public string Language = "";    // English name, or "" when unknown
        public string Title = "";
        public int Width, Height, Rank;
        public double Later;            // timing change in seconds: positive is later, negative is earlier
        public string Label { get; set; }
        public string Key { get { return Language + "|" + Title; } }
        public override string ToString() { return Label; }
    }

    public class VideoInfo
    {
        public double Duration, Fps, Width, Height;
        public int VideoIndex;
        public bool Hdr;
        public string Codec = "";
        public List<Track> Subtitles = new List<Track>();
        public List<Track> Audio = new List<Track>();
        public Track MainAudio;
        public List<int> FontStreams = new List<int>();
    }

    // An error whose text is written for the person using the app.
    public class FriendlyException : Exception { public FriendlyException(string m) : base(m) { } }

    public delegate void ProgressHandler(double fraction, TimeSpan? left);

    public static class Engine
    {
        public static readonly string[] VideoExt = { ".mkv", ".mp4", ".m4v", ".avi", ".mov", ".webm", ".ts", ".m2ts", ".wmv" };
        public static readonly string[] SubExt = { ".srt", ".ass", ".ssa", ".vtt" };
        static readonly string[] ImageCodecs = { "hdmv_pgs_subtitle", "dvd_subtitle", "dvb_subtitle", "xsub" };
        static readonly Regex Episode = new Regex(@"S(\d{1,2})[ ._-]?E(\d{1,3})", RegexOptions.IgnoreCase);

        static string ffmpeg, ffprobe;
        static string[] encoder;

        public static bool IsVideo(string p) { return VideoExt.Contains(Path.GetExtension(p).ToLowerInvariant()); }
        public static bool IsSubtitle(string p) { return SubExt.Contains(Path.GetExtension(p).ToLowerInvariant()); }

        // ---------- FFmpeg ----------

        public static bool FindTools()
        {
            ffmpeg = FindTool("ffmpeg.exe"); ffprobe = FindTool("ffprobe.exe");
            return ffmpeg != null && ffprobe != null;
        }

        static string FindTool(string name)
        {
            // Read the saved PATH too, so a fresh FFmpeg install works without signing out.
            var dirs = new List<string>();
            foreach (var t in new[] { EnvironmentVariableTarget.Process, EnvironmentVariableTarget.User, EnvironmentVariableTarget.Machine })
                dirs.AddRange((Environment.GetEnvironmentVariable("PATH", t) ?? "").Split(';'));
            foreach (var d in dirs)
            {
                try
                {
                    var p = Path.Combine(Environment.ExpandEnvironmentVariables(d.Trim().Trim('"')), name);
                    if (Path.IsPathRooted(p) && File.Exists(p)) return p;
                }
                catch (ArgumentException) { }
            }
            var packages = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Microsoft\WinGet\Packages");
            if (Directory.Exists(packages))
                foreach (var d in Directory.GetDirectories(packages, "Gyan.FFmpeg*"))
                {
                    var hit = Directory.GetFiles(d, name, SearchOption.AllDirectories).FirstOrDefault();
                    if (hit != null) return hit;
                }
            return null;
        }

        static string Quote(string a)
        {
            if (a.Length > 0 && a.IndexOfAny(new[] { ' ', '\t', '"' }) < 0) return a;
            var s = Regex.Replace(a, @"(\\*)""", @"$1$1\""");
            return "\"" + Regex.Replace(s, @"(\\+)$", "$1$1") + "\"";
        }

        // Runs a tool to the end. Lines on its normal output go to onLine; returns the exit code.
        static int Run(string exe, IEnumerable<string> args, string workDir, Action<string> onLine, StringBuilder errors, CancellationToken cancel)
        {
            var psi = new ProcessStartInfo(exe, string.Join(" ", args.Select(Quote)))
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
            };
            if (workDir != null) psi.WorkingDirectory = workDir;
            using (var p = new Process { StartInfo = psi })
            {
                p.ErrorDataReceived += (s, e) => { if (e.Data != null && errors != null) lock (errors) { if (errors.Length < 4000) errors.AppendLine(e.Data); } };
                p.Start();
                p.BeginErrorReadLine();
                using (cancel.Register(() => { try { p.Kill(); } catch (InvalidOperationException) { } catch (System.ComponentModel.Win32Exception) { } }))
                {
                    string line;
                    while ((line = p.StandardOutput.ReadLine()) != null) if (onLine != null) onLine(line);
                    p.WaitForExit();
                }
                cancel.ThrowIfCancellationRequested();
                return p.ExitCode;
            }
        }

        static string[] PickEncoder(CancellationToken cancel)
        {
            if (encoder != null) return encoder;
            var options = new[]
            {
                "-c:v h264_nvenc -preset p5 -rc vbr -cq 24 -b:v 0 -maxrate 8M -bufsize 16M",
                "-c:v h264_qsv -preset medium -global_quality 23 -maxrate 8M -bufsize 16M",
                "-c:v libx264 -preset veryfast -crf 21 -maxrate 8M -bufsize 16M"
            };
            foreach (var o in options)
            {
                var a = ("-v quiet -nostdin -f lavfi -i color=black:s=640x360:d=0.2 -pix_fmt yuv420p " + o + " -f null -").Split(' ');
                if (Run(ffmpeg, a, null, null, null, cancel) == 0) return encoder = o.Split(' ');
            }
            throw new FriendlyException("FFmpeg could not start on this laptop. Try reinstalling it.");
        }

        // ---------- iCloud ----------

        // True when the file is only a placeholder and Windows has to download it first.
        public static bool IsCloudOnly(string path)
        {
            var a = (int)File.GetAttributes(path);
            return (a & 0x400000) != 0 || (a & 0x1000) != 0;
        }

        public static void Download(string path, ProgressHandler progress, CancellationToken cancel)
        {
            var buf = new byte[1 << 20]; long done = 0;
            var clock = Stopwatch.StartNew();
            using (var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                int n; long total = s.Length;
                while ((n = s.Read(buf, 0, buf.Length)) > 0)
                {
                    cancel.ThrowIfCancellationRequested();
                    done += n; var f = (double)done / total;
                    progress(f, f > 0.02 ? (TimeSpan?)TimeSpan.FromSeconds(clock.Elapsed.TotalSeconds * (1 - f) / f) : null);
                }
            }
        }

        // ---------- reading a video ----------

        static object Get(IDictionary<string, object> d, string key) { object v; return d != null && d.TryGetValue(key, out v) ? v : null; }
        static string Str(IDictionary<string, object> d, string key) { return Convert.ToString(Get(d, key), CultureInfo.InvariantCulture) ?? ""; }
        static double Num(string s) { double v; return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v) ? v : 0; }
        static double Ratio(string s, char sep)
        {
            var p = s.Split(sep); if (p.Length != 2) return 0;
            var b = Num(p[1]); return b > 0 ? Num(p[0]) / b : 0;
        }

        static readonly Dictionary<string, string> OldCodes = new Dictionary<string, string>
        {
            {"fre","fra"},{"ger","deu"},{"dut","nld"},{"chi","zho"},{"cze","ces"},{"gre","ell"},{"per","fas"},{"rum","ron"},{"slo","slk"},{"may","msa"},{"ice","isl"}
        };
        static readonly CultureInfo[] Cultures = CultureInfo.GetCultures(CultureTypes.NeutralCultures).Where(c => c.Name != "").ToArray();

        public static string LanguageName(string code)
        {
            code = (code ?? "").ToLowerInvariant();
            if (code.Length < 2 || code == "und") return "";
            string better; if (OldCodes.TryGetValue(code, out better)) code = better;
            var c = Cultures.FirstOrDefault(x => x.ThreeLetterISOLanguageName == code || x.TwoLetterISOLanguageName == code);
            return c == null ? "" : Regex.Replace(c.EnglishName, @" \(.*\)$", "");
        }

        // "Film.ar.srt", "Film_eng.srt" and "2_English.srt" all say their language in the name.
        static string LanguageFromFileName(string name)
        {
            var m = Regex.Match(name, @"[._ -]([A-Za-z]{2,3})$");
            if (m.Success) { var l = LanguageName(m.Groups[1].Value); if (l != "") return l; }
            foreach (Match w in Regex.Matches(name, @"[A-Za-z]{4,}").Cast<Match>().Reverse())
            {
                var c = Cultures.FirstOrDefault(x => x.EnglishName.Equals(w.Value, StringComparison.OrdinalIgnoreCase));
                if (c != null) return c.EnglishName;
            }
            return "";
        }

        public static Track SubtitleFromFile(string path)
        {
            var lang = LanguageFromFileName(Path.GetFileNameWithoutExtension(path));
            return new Track
            {
                Kind = TrackKind.File, FilePath = path, Language = lang,
                Label = (lang != "" ? lang + " - file: " : "File: ") + Path.GetFileName(path)
            };
        }

        public static VideoInfo Probe(string path, CancellationToken cancel)
        {
            var json = new StringBuilder(); var err = new StringBuilder();
            var code = Run(ffprobe, new[] { "-v", "error", "-analyzeduration", "100M", "-probesize", "100M", "-show_streams", "-show_format", "-of", "json", path },
                null, l => json.AppendLine(l), err, cancel);
            if (code != 0) throw new FriendlyException("This file can't be read as a video. It may be damaged or not fully downloaded.");
            var root = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Deserialize<Dictionary<string, object>>(json.ToString());
            var streams = ((IEnumerable)(Get(root, "streams") ?? new object[0])).Cast<Dictionary<string, object>>().ToList();
            var info = new VideoInfo { Duration = Num(Str(Get(root, "format") as Dictionary<string, object>, "duration")) };

            var v = streams.FirstOrDefault(s => Str(s, "codec_type") == "video" && Str(Get(s, "disposition") as Dictionary<string, object>, "attached_pic") != "1");
            if (v == null) throw new FriendlyException("There is no picture in this file.");
            info.VideoIndex = (int)Num(Str(v, "index")); info.Codec = Str(v, "codec_name");
            info.Width = Num(Str(v, "width")); info.Height = Num(Str(v, "height"));
            var sar = Ratio(Str(v, "sample_aspect_ratio"), ':'); if (sar > 0) info.Width *= sar;
            var side = Get(v, "side_data_list") as IEnumerable;
            if (side != null)
                foreach (var d in side.Cast<Dictionary<string, object>>())
                    if (d.ContainsKey("rotation") && Math.Abs(Num(Str(d, "rotation"))) % 180 == 90) { var t = info.Width; info.Width = info.Height; info.Height = t; break; }
            info.Fps = Ratio(Str(v, "avg_frame_rate"), '/');
            var transfer = Str(v, "color_transfer"); info.Hdr = transfer == "smpte2084" || transfer == "arib-std-b67";

            int unknown = 0;
            foreach (var s in streams)
            {
                var type = Str(s, "codec_type"); var tags = Get(s, "tags") as Dictionary<string, object>; var disp = Get(s, "disposition") as Dictionary<string, object>;
                var index = (int)Num(Str(s, "index"));
                if (type == "attachment")
                {
                    if (Regex.IsMatch(Str(tags, "mimetype") + " " + Str(tags, "filename"), @"font|\.ttf|\.otf", RegexOptions.IgnoreCase)) info.FontStreams.Add(index);
                    continue;
                }
                if (type != "subtitle" && type != "audio") continue;
                var t = new Track { Index = index, Codec = Str(s, "codec_name"), Language = LanguageName(Str(tags, "language")), Title = Str(tags, "title") };
                t.Label = t.Language;
                if (t.Title != "" && t.Title != t.Language) t.Label = t.Label == "" ? t.Title : t.Label + " - " + t.Title;
                if (type == "audio")
                {
                    if (t.Label == "") t.Label = "Audio " + (info.Audio.Count + 1);
                    t.Kind = TrackKind.Audio; info.Audio.Add(t);
                    if (info.MainAudio == null || (Str(disp, "default") == "1" && info.MainAudio.Rank == 0)) { t.Rank = Str(disp, "default") == "1" ? 1 : 0; info.MainAudio = t; }
                    continue;
                }
                if (t.Label == "") t.Label = "Subtitles " + (++unknown) + " inside the video";
                var image = ImageCodecs.Contains(t.Codec);
                var forced = Str(disp, "forced") == "1" || Regex.IsMatch(t.Title, "forced|signs", RegexOptions.IgnoreCase);
                if (Str(disp, "hearing_impaired") == "1" && t.Title.IndexOf("SDH", StringComparison.OrdinalIgnoreCase) < 0) t.Label += " (hearing impaired)";
                if (forced) t.Label += " (only some lines)";
                t.Kind = image ? TrackKind.Image : TrackKind.Text;
                t.Rank = forced ? 3 : image ? 2 : 1;
                t.Width = (int)Num(Str(s, "width")); t.Height = (int)Num(Str(s, "height"));
                info.Subtitles.Add(t);
            }
            info.Subtitles = FindSubtitleFiles(path).Select(SubtitleFromFile).Concat(info.Subtitles.OrderBy(t => t.Rank)).ToList();
            return info;
        }

        public static string EpisodeOf(string name)
        {
            var m = Episode.Match(name);
            return m.Success ? int.Parse(m.Groups[1].Value) + "x" + int.Parse(m.Groups[2].Value) : null;
        }

        public static bool SubtitleBelongsTo(string subtitle, string video)
        {
            var s = Path.GetFileNameWithoutExtension(subtitle); var v = Path.GetFileNameWithoutExtension(video); var ep = EpisodeOf(v);
            return s.Equals(v, StringComparison.OrdinalIgnoreCase) || s.StartsWith(v + ".", StringComparison.OrdinalIgnoreCase) || (ep != null && EpisodeOf(s) == ep);
        }

        static List<string> FindSubtitleFiles(string video)
        {
            var dir = Path.GetDirectoryName(video); var name = Path.GetFileNameWithoutExtension(video);
            var dirs = new List<string> { dir };
            foreach (var n in new[] { "Subs", "Subtitles" })
            {
                var d = Path.Combine(dir, n);
                if (Directory.Exists(d)) { dirs.Add(d); if (Directory.Exists(Path.Combine(d, name))) dirs.Add(Path.Combine(d, name)); }
            }
            var onlyVideo = Directory.GetFiles(dir).Count(IsVideo) == 1;
            return dirs.SelectMany(d => Directory.GetFiles(d)).Where(IsSubtitle).Where(f =>
                SubtitleBelongsTo(f, video) || Path.GetFileName(Path.GetDirectoryName(f)) == name || (onlyVideo && EpisodeOf(Path.GetFileName(f)) == null)).ToList();
        }

        const string ToneMap = ",zscale=t=linear:npl=100,format=gbrpf32le,zscale=p=bt709,tonemap=hable:desat=0,zscale=t=bt709:m=bt709:r=tv";

        // A picture from early in the video, as PNG bytes. Null when none could be made.
        public static byte[] Thumbnail(string video, VideoInfo info, CancellationToken cancel)
        {
            var file = Path.Combine(Path.GetTempPath(), "tv-converter-" + Guid.NewGuid().ToString("N") + ".png");
            try
            {
                var k = Math.Min(640 / info.Width, 640 / info.Height);
                var at = (info.Duration * 0.18).ToString("0.###", CultureInfo.InvariantCulture);
                // "thumbnail" picks the most typical of the next pictures, which avoids black frames.
                Run(ffmpeg, new[] { "-v", "quiet", "-nostdin", "-y", "-ss", at, "-i", video, "-map", "0:" + info.VideoIndex, "-frames:v", "1",
                    "-vf", "thumbnail=60,scale=" + Even(info.Width * k) + ":" + Even(info.Height * k) + ",setsar=1" + (info.Hdr ? ToneMap : ""), file }, null, null, null, cancel);
                return File.Exists(file) ? File.ReadAllBytes(file) : null;
            }
            finally { try { File.Delete(file); } catch (IOException) { } }
        }

        // ---------- converting ----------

        // Old subtitle files are often not Unicode, which turns Arabic or accents into garbage.
        static void CopySubtitleAsUtf8(string source, string target)
        {
            var b = File.ReadAllBytes(source); string t;
            if (b.Length >= 2 && b[0] == 0xFF && b[1] == 0xFE) t = Encoding.Unicode.GetString(b);
            else if (b.Length >= 2 && b[0] == 0xFE && b[1] == 0xFF) t = Encoding.BigEndianUnicode.GetString(b);
            else
            {
                try { t = new UTF8Encoding(false, true).GetString(b); }
                catch (DecoderFallbackException)
                {
                    int high = b.Count(x => x >= 0x80), latin = b.Count(x => (x >= 65 && x <= 90) || (x >= 97 && x <= 122));
                    t = Encoding.GetEncoding(high > latin ? 1256 : 1252).GetString(b);   // mostly non-Latin: Arabic
                }
            }
            File.WriteAllText(target, t.TrimStart('\uFEFF'), new UTF8Encoding(false));
        }

        static int Even(double x) { return 2 * (int)Math.Round(x / 2); }

        public static string TargetPath(string video, string folder)
        {
            var name = Path.GetFileNameWithoutExtension(video);
            var p = Path.Combine(folder, name + " (TV).mp4");
            for (int i = 2; File.Exists(p); i++) p = Path.Combine(folder, name + " (TV " + i + ").mp4");
            return p;
        }

        static string Sec(double s) { return s.ToString("0.###", CultureInfo.InvariantCulture); }

        // Puts the chosen subtitles in the work folder under a plain name, so odd characters in titles never
        // reach the filter text. Does nothing when they are already there. Not for picture subtitles.
        static string PrepareSubtitle(string video, VideoInfo info, Track sub, string work, StringBuilder errors, CancellationToken cancel)
        {
            var ass = sub.Codec == "ass" || sub.Codec == "ssa";
            var name = sub.Kind == TrackKind.File ? "file" + (uint)sub.FilePath.ToLowerInvariant().GetHashCode() + Path.GetExtension(sub.FilePath).ToLowerInvariant()
                : "track" + sub.Index + (ass ? ".ass" : ".srt");
            var full = Path.Combine(work, name);
            if (File.Exists(full)) return name;
            if (sub.Kind == TrackKind.File)
            {
                if (!File.Exists(sub.FilePath)) throw new FriendlyException("The subtitle file is no longer there.");
                CopySubtitleAsUtf8(sub.FilePath, full);
                return name;
            }
            // Written under another name first: a stopped run must not leave half a file that looks finished.
            var part = "part-" + name;
            var c = Run(ffmpeg, new[] { "-v", "error", "-nostdin", "-y", "-i", video, "-map", "0:" + sub.Index, "-c:s", ass ? "ass" : "srt", part }, work, null, errors, cancel);
            if (c != 0 || !File.Exists(Path.Combine(work, part))) throw new FriendlyException("These subtitles can't be read. Try another subtitle track.");
            if (ass && info.FontStreams.Count > 0)
            {
                // Styled subtitles often bring their own fonts.
                Directory.CreateDirectory(Path.Combine(work, "fonts"));
                var a = new List<string> { "-v", "quiet", "-nostdin", "-y" }; int n = 0;
                foreach (var i in info.FontStreams) { a.Add("-dump_attachment:" + i); a.Add("fonts/f" + (n++) + ".ttf"); }
                a.AddRange(new[] { "-i", video, "-map", "0:" + info.VideoIndex, "-frames:v", "1", "-f", "null", "-" });
                Run(ffmpeg, a, work, null, null, cancel);
            }
            File.Move(Path.Combine(work, part), full);
            return name;
        }

        // Everything FFmpeg needs to make the copy, or only "length" seconds of it starting at "from".
        // "later" moves the subtitles: positive is later, negative is earlier.
        static List<string> Arguments(string video, VideoInfo info, Track sub, Track audio, int fontSize, double later, double from, double length,
            int maxW, int maxH, string work, string output, StringBuilder errors, CancellationToken cancel, out double fps)
        {
            var enc = PickEncoder(cancel);
            // Picture size: square pixels, at most maxW x maxH, even numbers.
            double k = Math.Min(1, Math.Min(maxW / info.Width, maxH / info.Height));
            int w = Even(info.Width * k), h = Even(info.Height * k);
            var chain = "scale=" + w + ":" + h + ",setsar=1";
            fps = info.Fps;
            if (fps > 31 && fps < 61) { fps /= 2; chain = "fps=" + fps.ToString("0.######", CultureInfo.InvariantCulture) + "," + chain; }  // older Chromecasts stop at 30 in full HD
            if (info.Hdr) chain += ToneMap;
            chain += ",format=yuv420p";

            var read = new[] { "-analyzeduration", "100M", "-probesize", "100M" };
            var input = new List<string>(read); var second = new List<string>();
            if (from > 0) input.AddRange(new[] { "-ss", Sec(from) });
            if (length > 0) input.AddRange(new[] { "-t", Sec(length) });
            var move = Math.Round(later - from, 3);   // how far the subtitles move against the output's own clock
            var pic = "[0:" + info.VideoIndex + "]" + chain;
            string graph;
            if (sub.Kind == TrackKind.File || sub.Kind == TrackKind.Text)
            {
                var name = PrepareSubtitle(video, info, sub, work, errors, cancel);
                var styled = name.EndsWith(".ass") || name.EndsWith(".ssa");
                var draw = "subtitles=" + name + (!styled ? ":force_style='FontName=Arial,FontSize=" + fontSize + ",Outline=1.2,Shadow=0.4,MarginV=16'"   // sizes are on a 288-line scale
                    : Directory.Exists(Path.Combine(work, "fonts")) ? ":fontsdir=fonts" : "");
                // The subtitles are looked up by the picture's time, so change that time while they are drawn and then put it back.
                if (move != 0) draw = "setpts=PTS-round(" + Sec(move) + "/TB)," + draw + ",setpts=PTS+round(" + Sec(move) + "/TB)";
                graph = pic + "," + draw + "[out]";
            }
            else if (sub.Kind == TrackKind.Image)
            {
                int cw = w, ch = h; var canvas = new string[0];
                if (sub.Codec == "hdmv_pgs_subtitle")
                {
                    // Blu-ray subtitles are placed on the full 16:9 screen, black bars included, so put the bars back first.
                    int sw = sub.Width, sh = sub.Height;
                    if (sw <= 0 || sh <= 0) { sw = 1920; sh = 1080; canvas = new[] { "-canvas_size", "1920x1080" }; }
                    var sk = Math.Min(1, Math.Min((double)maxW / sw, (double)maxH / sh));
                    cw = Math.Max(w, Even(sw * sk)); ch = Math.Max(h, Even(sh * sk));
                    pic += ",pad=" + cw + ":" + ch + ":(ow-iw)/2:(oh-ih)/2";
                }
                var source = "0:" + sub.Index;
                if (move == 0) input.AddRange(canvas);
                else
                {
                    // Read the video a second time, only for its subtitles, starting earlier or later than the picture.
                    second.AddRange(read); second.AddRange(canvas);
                    second.AddRange(new[] { move > 0 ? "-itsoffset" : "-ss", Sec(Math.Abs(move)), "-i", video });
                    source = "1:" + sub.Index;
                }
                graph = pic + "[pic];[" + source + "]scale=" + cw + ":" + ch + "[txt];[pic][txt]overlay=eof_action=pass,format=yuv420p[out]";
            }
            else graph = pic + "[out]";

            var args = new List<string> { "-v", "error", "-nostdin", "-y", "-progress", "pipe:1", "-nostats" };
            args.AddRange(input); args.Add("-i"); args.Add(video); args.AddRange(second);
            args.AddRange(new[] { "-filter_complex", graph, "-map", "[out]" });
            if (audio != null) args.AddRange(new[] { "-map", "0:" + audio.Index, "-c:a", "aac", "-b:a", "192k", "-ac", "2", "-ar", "48000", "-af", "aresample=async=1:first_pts=0" });
            args.AddRange(enc);
            if (length > 0) args.AddRange(new[] { "-t", Sec(length) });
            // No subtitle, data or chapter tracks: VLC must see nothing but picture and sound.
            args.AddRange(new[] { "-profile:v", "high", "-g", "96", "-sn", "-dn", "-map_chapters", "-1", "-map_metadata", "-1", "-movflags", "+faststart", output });
            return args;
        }

        public const double ClipLength = 15;

        // The best moment near "place" (0 to 1) for a test clip: where the most subtitle lines are.
        static double FindTalk(string subtitles, double place, double duration)
        {
            var last = Math.Max(0, duration - ClipLength); var middle = Math.Min(last, duration * place);
            if (subtitles == null || !File.Exists(subtitles)) return middle;
            var times = new List<double>();
            foreach (var line in File.ReadLines(subtitles))
            {
                var m = Regex.Match(line, @"^(?:Dialogue:[^,]*,)?\s*(?:(\d+):)?(\d\d):(\d\d)[.,](\d{2,3})(?:\s*-->|,)");
                if (m.Success) times.Add((m.Groups[1].Success ? Num(m.Groups[1].Value) * 3600 : 0) + Num(m.Groups[2].Value) * 60 + Num(m.Groups[3].Value) + Num("0." + m.Groups[4].Value));
            }
            var near = times.Where(t => Math.Abs(t - middle) < duration * 0.07).ToList();
            if (near.Count == 0) return middle;
            var best = near.OrderByDescending(t => times.Count(x => x >= t && x < t + ClipLength - 3)).First();
            return Math.Max(0, Math.Min(last, best - 2));
        }

        // Makes a short piece of the copy to check the timing with. "work" is kept between clips of the same video,
        // so changing the timing only takes a moment. "start" is where in the video the clip begins.
        public static string MakeClip(string video, VideoInfo info, Track sub, Track audio, int fontSize, double later, double place, string work, out double start, CancellationToken cancel)
        {
            Directory.CreateDirectory(work);
            var errors = new StringBuilder(); double fps;
            var text = sub.Kind == TrackKind.File || sub.Kind == TrackKind.Text ? Path.Combine(work, PrepareSubtitle(video, info, sub, work, errors, cancel)) : null;
            start = Math.Round(FindTalk(text, place, info.Duration), 3);
            var name = "clip-" + Guid.NewGuid().ToString("N") + ".mp4";
            var args = Arguments(video, info, sub, audio, fontSize, later, start, ClipLength, 1280, 720, work, name, errors, cancel, out fps);
            if (Run(ffmpeg, args, work, null, errors, cancel) != 0) throw new FriendlyException("The test clip couldn't be made. " + (errors.ToString().Split('\n').FirstOrDefault() ?? "").Trim());
            return Path.Combine(work, name);
        }

        // Returns the path of the finished copy.
        public static string ConvertVideo(string video, VideoInfo info, Track sub, Track audio, int fontSize, double later, string folder, ProgressHandler progress, CancellationToken cancel)
        {
            var temp = Path.GetTempPath();
            var size = new FileInfo(video).Length;
            if (new DriveInfo(Path.GetPathRoot(temp)).AvailableFreeSpace < 3L * 1024 * 1024 * 1024 + 2 * size)
                throw new FriendlyException("There isn't enough free space on this laptop for the copy.");

            var work = Path.Combine(temp, "tv-converter-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(work);
            try
            {
                var errors = new StringBuilder(); double fps;
                var args = Arguments(video, info, sub, audio, fontSize, later, 0, 0, 1920, 1080, work, "out.mp4", errors, cancel, out fps);

                // Count pictures, not time: ffmpeg's time follows the sound, which finishes long before the picture.
                var frames = info.Duration * fps; var clock = Stopwatch.StartNew();
                var code = Run(ffmpeg, args, work, line =>
                {
                    if (!line.StartsWith("frame=") || frames <= 0) return;
                    var f = Math.Min(1, Num(line.Substring(6).Trim()) / frames);
                    progress(f, f > 0.01 ? (TimeSpan?)TimeSpan.FromSeconds(clock.Elapsed.TotalSeconds * (1 - f) / f) : null);
                }, errors, cancel);
                if (code != 0) throw new FriendlyException("The conversion failed. " + (errors.ToString().Split('\n').FirstOrDefault() ?? "").Trim());

                // Check the copy is complete before handing it over.
                var made = Path.Combine(work, "out.mp4"); var len = "";
                Run(ffprobe, new[] { "-v", "error", "-show_entries", "format=duration", "-of", "csv=p=0", made }, null, l => len += l, null, cancel);
                if (info.Duration > 0 && Num(len.Trim()) < info.Duration * 0.97 - 2)
                    throw new FriendlyException("The copy came out too short, so it was thrown away. The original may be damaged.");
                Directory.CreateDirectory(folder);
                var target = TargetPath(video, folder);
                File.Move(made, target);
                return target;
            }
            finally { TryDelete(work); }
        }

        public static void TryDelete(string dir)
        {
            for (int i = 0; i < 5; i++)
            {
                try { if (Directory.Exists(dir)) Directory.Delete(dir, true); return; }
                catch (IOException) { Thread.Sleep(200); }
                catch (UnauthorizedAccessException) { Thread.Sleep(200); }
            }
        }

        // If the laptop lost power mid-conversion, a half-made copy is left behind. Clear out old ones.
        public static void CleanOldWork()
        {
            foreach (var d in Directory.GetDirectories(Path.GetTempPath(), "tv-converter-*"))
                if (Directory.GetLastWriteTime(d) < DateTime.Now.AddDays(-1)) TryDelete(d);
        }

        [DllImport("kernel32.dll")] static extern uint SetThreadExecutionState(uint flags);
        // Must be called from the same thread both times (the window's thread).
        public static void KeepAwake(bool on) { SetThreadExecutionState(on ? 0x80000001u : 0x80000000u); }
    }
}
