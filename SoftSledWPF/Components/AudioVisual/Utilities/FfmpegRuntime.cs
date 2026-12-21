using System;
using System.IO;
using System.Reflection;
using System.Threading;
using FFmpeg.AutoGen;
using SoftSled.Components.Diagnostics;

namespace SoftSled.Components.AudioVisual.Utilities {

    /// <summary>
    /// Resolves the bundled native FFmpeg DLL directory for the CURRENT
    /// process architecture. The DLLs ship under
    /// <c>&lt;exeDir&gt;\Tools\ffmpeg\x64</c> and <c>...\x86</c>; a 32-bit
    /// process must load the x86 set and a 64-bit process the x64 set, or
    /// FFmpeg.AutoGen fails to load avcodec/avutil with a "module not found".
    /// Mirrors the arch selection the native RDP loader uses in App.xaml.cs.
    /// </summary>
    internal static class FfmpegRuntime {
        public static string NativeDir() {
            string baseDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            string arch = Environment.Is64BitProcess ? "x64" : "x86";
            return Path.Combine(baseDir, "Tools", "ffmpeg", arch);
        }

        /// <summary>Load the deinterlacing library in the background at startup.
        /// FFmpeg.AutoGen otherwise loads it when the first MPEG-2 picture is
        /// decoded, and that load has been seen to stall for 1-3s mid-playback,
        /// holding the picture back. Failure is harmless: it is then loaded on
        /// first use as before.</summary>
        public static void PreloadInBackground(Logger log) {
            var t = new Thread(() => {
                try {
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    ffmpeg.RootPath = NativeDir();
                    ffmpeg.avfilter_version();
                    log?.LogInfo($"[ffmpeg] deinterlacer library preloaded in {sw.ElapsedMilliseconds}ms");
                } catch (Exception ex) {
                    try { log?.LogError($"[ffmpeg] preload failed (will load on first use): {ex.Message}"); } catch { }
                }
            }) { IsBackground = true, Name = "FfmpegPreload" };
            t.Start();
        }
    }
}
