using System;
using System.Runtime.CompilerServices;
using APIShared.Internal;

namespace APIShared.Automation
{
    public sealed partial class AutomationRun
    {
        /// <summary>Requests a PNG screenshot of the game window at a new absolute file path.</summary>
        /// <remarks>Unity-thread only; does not change the game or simulation (it writes only a removed probe file
        /// and the screenshot). The path must be fully qualified, end in <c>.png</c>, lie in
        /// an existing directory that accepts a test write, and must not exist yet. APIShared overwrites nothing, but
        /// a file that someone else creates at that path before Unity writes at the end of the frame may be
        /// overwritten; use a path only your run writes. Returns
        /// false with a reason instead of throwing. True means Unity accepted the request: it writes the file
        /// asynchronously at the end of the current frame and reports no later failure. To use the file, wait in
        /// the step with <c>AutomationWait.Until("screenshot", () =&gt; File.Exists(path))</c> followed by
        /// <see cref="AutomationWait.NextFrame"/>, within the step deadline. A minimized or hidden window may
        /// produce no file.</remarks>
        public bool TryCaptureScreenshot(string path, out string reason)
        {
            if (!UnityMainThreadDispatch.IsMainThread) { reason = "Screenshots require the Unity main thread."; return false; }
            if (!ScreenshotTarget.TryPrepare(path, out string fullPath, out reason)) return false;
            try { RequestScreenshot(fullPath); }
            catch (Exception error)
            {
                reason = "Unity refused the screenshot: " + error.GetType().Name + ": " + error.Message;
                return false;
            }
            reason = string.Empty;
            return true;
        }

        // Separate so that the validation path never needs the Unity screen-capture module.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void RequestScreenshot(string fullPath) => UnityEngine.ScreenCapture.CaptureScreenshot(fullPath);
    }
}
