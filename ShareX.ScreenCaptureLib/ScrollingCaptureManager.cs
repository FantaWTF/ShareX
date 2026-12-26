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

using ShareX.HelpersLib;
using SkiaSharp;
using System;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Bitmap = SkiaSharp.SKBitmap;

namespace ShareX.ScreenCaptureLib
{
    internal class ScrollingCaptureManager : IDisposable
    {
        // A page can stand still for a moment while it loads more content, so the end is only assumed after a few attempts to scroll.
        private const int MaxStillFrames = 3;

        public ScrollingCaptureOptions Options { get; private set; }
        public Bitmap Result { get; private set; }
        public bool IsCapturing { get; private set; }

        private Bitmap lastScreenshot;
        private Bitmap previousScreenshot;
        private bool stopRequested;
        private ScrollingCaptureStatus status;
        private readonly ScrollingCaptureStitcher stitcher = new();
        private WindowInfo selectedWindow;
        private Rectangle selectedRectangle;
        private readonly RegionCaptureOptions regionCaptureOptions;

        public ScrollingCaptureManager(ScrollingCaptureOptions options, RegionCaptureOptions regionCaptureOptions = null)
        {
            Options = options;
            this.regionCaptureOptions = regionCaptureOptions;
        }

        public void Dispose()
        {
            Reset();
        }

        private void Reset(bool keepResult = false)
        {
            if (lastScreenshot != null)
            {
                lastScreenshot.Dispose();
                lastScreenshot = null;
            }

            if (previousScreenshot != null)
            {
                previousScreenshot.Dispose();
                previousScreenshot = null;
            }

            if (!keepResult && Result != null)
            {
                Result.Dispose();
                Result = null;
            }
        }

        public async Task<ScrollingCaptureStatus> StartCapture()
        {
            if (!IsCapturing && selectedWindow != null && !selectedRectangle.IsEmpty)
            {
                IsCapturing = true;
                stopRequested = false;
                status = ScrollingCaptureStatus.Failed;
                Reset();

                ScrollingCaptureRegionWindow regionWindow = null;

                if (Options.ShowRegion)
                {
                    regionWindow = new ScrollingCaptureRegionWindow(selectedRectangle);
                    regionWindow.Show();
                }

                try
                {
                    selectedWindow.Activate();

                    await Task.Delay(Options.StartDelay);

                    if (Options.AutoScrollTop)
                    {
                        InputHelpers.SendKeyPress(VirtualKeyCode.HOME);
                        NativeMethods.SendMessage(selectedWindow.Handle, (int)WindowsMessages.VSCROLL, (int)ScrollBarCommands.SB_TOP, 0);

                        await Task.Delay(Options.ScrollDelay);
                    }

                    Screenshot screenshot = new Screenshot()
                    {
                        CaptureCursor = false
                    };

                    int stillFrames = 0;

                    while (!stopRequested)
                    {
                        lastScreenshot = screenshot.CaptureRectangle(selectedRectangle);

                        bool isStill = CompareLastTwoImages();

                        if (isStill && stillFrames + 1 >= MaxStillFrames)
                        {
                            break;
                        }

                        switch (Options.ScrollMethod)
                        {
                            case ScrollMethod.MouseWheel:
                                InputHelpers.SendMouseWheel(-120 * Options.ScrollAmount);
                                break;
                            case ScrollMethod.DownArrow:
                                for (int i = 0; i < Options.ScrollAmount; i++)
                                {
                                    InputHelpers.SendKeyPress(VirtualKeyCode.DOWN);
                                }
                                break;
                            case ScrollMethod.PageDown:
                                InputHelpers.SendKeyPress(VirtualKeyCode.NEXT);
                                break;
                            case ScrollMethod.ScrollMessage:
                                for (int i = 0; i < Options.ScrollAmount; i++)
                                {
                                    NativeMethods.SendMessage(selectedWindow.Handle, (int)WindowsMessages.VSCROLL, (int)ScrollBarCommands.SB_LINEDOWN, 0);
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
                            if (previousScreenshot != null)
                            {
                                previousScreenshot.Dispose();
                            }

                            previousScreenshot = lastScreenshot;
                            lastScreenshot = null;
                        }

                        int delay = Options.ScrollDelay - (int)timer.ElapsedMilliseconds;

                        if (delay > 0)
                        {
                            await Task.Delay(delay);
                        }
                    }
                }
                finally
                {
                    regionWindow?.Close();

                    Reset(true);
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
            RegionCaptureOptions selectionOptions = new RegionCaptureOptions()
            {
                ActiveMonitorMode = regionCaptureOptions != null && regionCaptureOptions.ActiveMonitorMode
            };

            var selection = await RegionCaptureTasks.GetRectangleRegionAsync(selectionOptions);
            if (selection == null)
            {
                return false;
            }

            selectedRectangle = selection.Value.Rectangle;
            selectedWindow = selection.Value.WindowInfo;
            return selectedWindow != null;
        }

        private bool IsScrollReachedBottom(IntPtr handle)
        {
            SCROLLINFO scrollInfo = new SCROLLINFO();
            scrollInfo.cbSize = (uint)Marshal.SizeOf(scrollInfo);
            scrollInfo.fMask = (uint)(ScrollInfoMask.SIF_RANGE | ScrollInfoMask.SIF_PAGE | ScrollInfoMask.SIF_TRACKPOS);

            if (NativeMethods.GetScrollInfo(handle, (int)SBOrientation.SB_VERT, ref scrollInfo))
            {
                return scrollInfo.nMax == scrollInfo.nTrackPos + scrollInfo.nPage - 1;
            }

            return CompareLastTwoImages();
        }

        private bool CompareLastTwoImages()
        {
            if (lastScreenshot != null && previousScreenshot != null)
            {
                return SkiaImageHelpers.CompareImages(lastScreenshot, previousScreenshot);
            }

            return false;
        }

        private async Task<ScrollingCaptureStitchResult> CombineImagesAsync(Bitmap currentImage)
        {
            return await Task.Run(() => CombineImages(currentImage));
        }

        private ScrollingCaptureStitchResult CombineImages(Bitmap currentImage)
        {
            if (Result == null)
            {
                Result = stitcher.Start(currentImage, Options.AutoIgnoreBottomEdge);
                status = ScrollingCaptureStatus.Successful;

                return ScrollingCaptureStitchResult.Appended;
            }

            ScrollingCaptureStitchResult stitchResult = stitcher.Append(Result, currentImage, out Bitmap newResult);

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
