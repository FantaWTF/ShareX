#region License Information (GPL v3)

/*
    ShareX - A program that allows you to take screenshots and share any file type
    Copyright (c) 2007-2026 ShareX Team

    This program is free software; you can redistribute it and/or
    modify it under the terms of the GNU General Public License
    as published by the Free Software Foundation; either version 2
    of the License, or (at your option) any later version.

    This program is distributed in the hope that it will be useful,
    but WITHOUT ANY WARRANTY; without even the implied warranty of
    MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
    GNU General Public License for more details.

    You should have received a copy of the GNU General Public License
    along with this program; if not, write to the Free Software
    Foundation, Inc., 51 Franklin Street, Fifth Floor, Boston, MA  02110-1301, USA.

    Optionally you can also view the license at <http://www.gnu.org/licenses/>.
*/

#endregion License Information (GPL v3)

#nullable enable

using ShareX.HelpersLib;
using ShareX.Platform;
using SkiaSharp;
using System;
using System.Diagnostics;
using System.Drawing;
using System.Threading;
using System.Threading.Tasks;
using Bitmap = SkiaSharp.SKBitmap;

namespace ShareX.ScreenCaptureLib
{
    /// <summary>What scrolling capture needs from the desktop. Tests replace it; the default uses the platform services.</summary>
    internal class ScrollingCaptureHost
    {
        public virtual FeatureSupport CaptureSupport => PlatformServices.Current.ScreenCapture.Support;
        public virtual IInputService Input => PlatformServices.Current.Input;
        public virtual void ActivateWindow(long handle) => PlatformServices.Current.Windows.ActivateWindow(handle);
        public virtual Task<SKBitmap?> CaptureAsync(Rectangle rectangle) => new Screenshot { CaptureCursor = false }.CaptureRectangleAsync(rectangle);
        public virtual Task<(Rectangle Rectangle, PlatformWindow? Window)?> SelectAsync(RegionCaptureOptions options) => RegionCaptureTasks.GetRectangleRegionAsync(options);
        public virtual Task Delay(int milliseconds, CancellationToken cancellationToken) => Task.Delay(Math.Max(0, milliseconds), cancellationToken);

        public virtual IDisposable? ShowRegion(Rectangle rectangle)
        {
            ScrollingCaptureRegionWindow window = new ScrollingCaptureRegionWindow(rectangle);
            window.Show();
            return new CloseOnDispose(window);
        }

        private sealed class CloseOnDispose(ScrollingCaptureRegionWindow window) : IDisposable
        {
            public void Dispose() => window.Close();
        }
    }

    internal class ScrollingCaptureManager : IDisposable
    {
        // A page can stand still for a moment while it loads more content, so the end is only assumed after a few attempts to scroll.
        private const int MaxStillFrames = 3;

        public ScrollingCaptureOptions Options { get; private set; }
        public SKBitmap? Result { get; private set; }
        public bool IsCapturing { get; private set; }

        /// <summary>Why the last capture stopped early because the desktop no longer allowed it, or null.</summary>
        public string? FailureReason { get; private set; }

        private readonly ScrollingCaptureHost host;
        private readonly CancellationTokenSource lifetime = new CancellationTokenSource();
        private bool disposed;

        private SKBitmap? lastScreenshot;
        private SKBitmap? previousScreenshot;
        private bool stopRequested;
        private ScrollingCaptureStatus status;
        private readonly ScrollingCaptureStitcher stitcher = new ScrollingCaptureStitcher();
        private PlatformWindow? selectedWindow;
        private Rectangle selectedRectangle;
        private readonly RegionCaptureOptions? regionCaptureOptions;

        public ScrollingCaptureManager(ScrollingCaptureOptions options, RegionCaptureOptions? regionCaptureOptions = null) : this(options, new ScrollingCaptureHost())
        {
            this.regionCaptureOptions = regionCaptureOptions;
        }

        internal ScrollingCaptureManager(ScrollingCaptureOptions options, ScrollingCaptureHost host)
        {
            Options = options;
            this.host = host;
        }

        /// <summary>Stops a running capture at its next step (delays end at once) and releases the images.</summary>
        public void Dispose()
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            stopRequested = true;
            lifetime.Cancel();

            if (!IsCapturing)
            {
                Reset();
            }
        }

        private void Reset(bool keepResult = false)
        {
            lastScreenshot?.Dispose();
            lastScreenshot = null;

            previousScreenshot?.Dispose();
            previousScreenshot = null;

            if (!keepResult)
            {
                Result?.Dispose();
                Result = null;
            }
        }

        /// <summary>The input a scroll method needs, so it is checked right before each use.</summary>
        internal static FeatureSupport GetMethodSupport(IInputService input, ScrollMethod method) => method switch
        {
            ScrollMethod.MouseWheel => input.MouseWheelSupport,
            ScrollMethod.DownArrow or ScrollMethod.PageDown => input.KeyboardSupport,
            ScrollMethod.ScrollMessage => input.WindowScrollSupport,
            _ => FeatureSupport.NotSupported("Unknown scroll method.")
        };

        /// <summary>Capture and the scroll method's input must both still work; the desktop can change while ShareX waits.</summary>
        private bool CheckPrerequisites()
        {
            FeatureSupport capture = host.CaptureSupport;
            FeatureSupport method = capture.IsSupported ? GetMethodSupport(host.Input, Options.ScrollMethod) : capture;

            if (method.IsSupported)
            {
                return true;
            }

            FailureReason = method.Reason;
            DebugHelper.WriteLine("Scrolling capture stopped: " + method.Reason);
            return false;
        }

        public async Task<ScrollingCaptureStatus> StartCapture()
        {
            if (!disposed && !IsCapturing && selectedWindow != null && !selectedRectangle.IsEmpty)
            {
                IsCapturing = true;
                stopRequested = false;
                status = ScrollingCaptureStatus.Failed;
                FailureReason = null;
                Reset();

                CancellationToken cancellationToken = lifetime.Token;
                IDisposable? regionWindow = Options.ShowRegion ? host.ShowRegion(selectedRectangle) : null;

                try
                {
                    host.ActivateWindow(selectedWindow.Handle);

                    await host.Delay(Options.StartDelay, cancellationToken);

                    if (!CheckPrerequisites())
                    {
                        return status;
                    }

                    if (Options.AutoScrollTop)
                    {
                        // Send each way of reaching the top that this desktop allows; Windows allows both, as before.
                        IInputService input = host.Input;

                        if (input.KeyboardSupport.IsSupported)
                        {
                            input.SendKeyPress(VirtualKeys.Home);
                        }

                        if (input.WindowScrollSupport.IsSupported)
                        {
                            input.ScrollWindow(selectedWindow.Handle, WindowScrollCommand.Top);
                        }

                        await host.Delay(Options.ScrollDelay, cancellationToken);
                    }

                    int stillFrames = 0;

                    while (!stopRequested)
                    {
                        if (!CheckPrerequisites())
                        {
                            break;
                        }

                        lastScreenshot = await host.CaptureAsync(selectedRectangle);

                        bool isStill = CompareLastTwoImages();

                        if (stopRequested || (isStill && stillFrames + 1 >= MaxStillFrames))
                        {
                            break;
                        }

                        if (!CheckPrerequisites())
                        {
                            break;
                        }

                        IInputService input = host.Input;

                        switch (Options.ScrollMethod)
                        {
                            case ScrollMethod.MouseWheel:
                                input.SendMouseWheel(-Options.ScrollAmount);
                                break;
                            case ScrollMethod.DownArrow:
                                for (int i = 0; i < Options.ScrollAmount; i++)
                                {
                                    input.SendKeyPress(VirtualKeys.Down);
                                }
                                break;
                            case ScrollMethod.PageDown:
                                input.SendKeyPress(VirtualKeys.PageDown);
                                break;
                            case ScrollMethod.ScrollMessage:
                                for (int i = 0; i < Options.ScrollAmount; i++)
                                {
                                    input.ScrollWindow(selectedWindow.Handle, WindowScrollCommand.LineDown);
                                }
                                break;
                        }

                        Stopwatch timer = Stopwatch.StartNew();

                        if (lastScreenshot != null && !isStill)
                        {
                            ScrollingCaptureStitchResult stitchResult = await CombineImagesAsync(lastScreenshot);

                            if (stitchResult == ScrollingCaptureStitchResult.NoMatch)
                            {
                                break;
                            }

                            isStill = stitchResult == ScrollingCaptureStitchResult.NotMoved;
                        }

                        stillFrames = isStill ? stillFrames + 1 : 0;

                        if (stillFrames >= MaxStillFrames)
                        {
                            break;
                        }

                        if (stopRequested)
                        {
                            break;
                        }

                        if (lastScreenshot != null)
                        {
                            previousScreenshot?.Dispose();
                            previousScreenshot = lastScreenshot;
                            lastScreenshot = null;
                        }

                        int delay = Options.ScrollDelay - (int)timer.ElapsedMilliseconds;

                        if (delay > 0)
                        {
                            await host.Delay(delay, cancellationToken);
                        }
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // Disposed while waiting: stop quietly.
                }
                finally
                {
                    regionWindow?.Dispose();

                    // A disposed manager keeps nothing; otherwise the result stays for the caller.
                    Reset(!disposed);
                    IsCapturing = false;
                }
            }

            return status;
        }

        public void StopCapture()
        {
            if (IsCapturing)
            {
                stopRequested = true;
            }
        }

        public async Task<bool> SelectWindowAsync()
        {
            // Window detection must stay on to select a window to scroll, so only the active monitor setting is taken from the user's region capture options.
            var selection = await host.SelectAsync(new RegionCaptureOptions
            {
                ActiveMonitorMode = regionCaptureOptions != null && regionCaptureOptions.ActiveMonitorMode
            });

            // The selector cannot be cancelled from here; if the capture was closed meanwhile, ignore what it returns.
            if (selection == null || disposed)
            {
                return false;
            }

            selectedRectangle = selection.Value.Rectangle;
            selectedWindow = selection.Value.Window;
            return selectedWindow != null;
        }

        private bool CompareLastTwoImages()
        {
            if (lastScreenshot != null && previousScreenshot != null &&
                lastScreenshot.Width == previousScreenshot.Width && lastScreenshot.Height == previousScreenshot.Height)
            {
                return lastScreenshot.GetPixelSpan().SequenceEqual(previousScreenshot.GetPixelSpan());
            }

            return false;
        }

        private Task<ScrollingCaptureStitchResult> CombineImagesAsync(SKBitmap currentImage)
        {
            return Task.Run(() => CombineImages(currentImage));
        }

        private ScrollingCaptureStitchResult CombineImages(SKBitmap currentImage)
        {
            if (Result == null)
            {
                Result = stitcher.Start(currentImage, Options.AutoIgnoreBottomEdge);
                status = ScrollingCaptureStatus.Successful;

                return ScrollingCaptureStitchResult.Appended;
            }

            ScrollingCaptureStitchResult stitchResult = stitcher.Append(Result, currentImage, out SKBitmap? newResult);

            if (newResult != null)
            {
                Result.Dispose();
                Result = newResult;
            }

            if (stitchResult == ScrollingCaptureStitchResult.Guessed)
            {
                status = ScrollingCaptureStatus.PartiallySuccessful;
            }
            else if (stitchResult == ScrollingCaptureStitchResult.NoMatch)
            {
                // The capture ends with what it has.
                status = Result.Height > currentImage.Height ? ScrollingCaptureStatus.PartiallySuccessful : ScrollingCaptureStatus.Failed;
            }

            return stitchResult;
        }
    }
}
