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

using ShareX.Platform;
using ShareX.ScreenCaptureLib;
using SkiaSharp;
using System;
using System.Drawing;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace ShareX.ImageEditor.Tests;

/// <summary>Scrolls a simulated page through the scrolling capture and checks the stitched image.</summary>
public sealed class ScrollingCaptureStitchingTests
{
    private const int ViewWidth = 600, ViewHeight = 500, PageHeight = 2345, WheelStep = 60;

    private static readonly SKColor PopupColor = new SKColor(255, 0, 255);
    private static readonly SKColor HeaderColor = new SKColor(0, 200, 255);

    /// <summary>A page that scrolls with the mouse wheel, with optional content that does not scroll with it.</summary>
    private sealed class PageHost : ScrollingCaptureHost, IInputService
    {
        private readonly SKBitmap page;
        private int position, captures, wheelEvents;

        public PageHost(SKBitmap page) => this.page = page;

        /// <summary>Draws on top of the visible part of the page. The arguments are the canvas, the scroll position and the capture number.</summary>
        public Action<SKCanvas, int, int>? DrawOver { get; init; }

        /// <summary>The number of the wheel event that the page does not react to, as if it was busy.</summary>
        public int IgnoredWheelEvent { get; init; }

        /// <summary>Returns how far the page moves at the given wheel event, for pages that do not move the same distance every time.</summary>
        public Func<int, int>? ScrollDistance { get; init; }

        public FeatureSupport KeyboardSupport => FeatureSupport.Supported;
        public FeatureSupport MouseWheelSupport => FeatureSupport.Supported;
        public FeatureSupport WindowScrollSupport => FeatureSupport.Supported;
        public FeatureSupport MouseHookSupport => FeatureSupport.NotSupported("Not used.");
        public bool SendKeyPress(int virtualKey) => true;
        public bool ScrollWindow(long windowHandle, WindowScrollCommand command) => true;
        public IDisposable HookMouse(IGlobalMouseListener listener) => throw new NotSupportedException();

        public bool SendMouseWheel(int detents)
        {
            if (++wheelEvents != IgnoredWheelEvent)
            {
                position = Math.Clamp(position + (ScrollDistance?.Invoke(wheelEvents) ?? -detents * WheelStep), 0, page.Height - ViewHeight);
            }

            return true;
        }

        public override FeatureSupport CaptureSupport => FeatureSupport.Supported;
        public override IInputService Input => this;
        public override void ActivateWindow(long handle) { }
        public override IDisposable? ShowRegion(Rectangle rectangle) => null;
        public override Task Delay(int milliseconds, CancellationToken cancellationToken) => Task.CompletedTask;

        public override Task<(Rectangle Rectangle, PlatformWindow? Window)?> SelectAsync(RegionCaptureOptions options) =>
            Task.FromResult<(Rectangle, PlatformWindow?)?>((new Rectangle(0, 0, ViewWidth, ViewHeight),
                new PlatformWindow(7, "Page", null, null, new PlatformRectangle(0, 0, ViewWidth, ViewHeight), false)));

        public override Task<SKBitmap?> CaptureAsync(Rectangle rectangle)
        {
            // A capture that never finds the end must fail the test instead of hanging it.
            Assert.True(++captures < 100, "The capture did not stop at the end of the page.");

            SKBitmap view = new SKBitmap(new SKImageInfo(ViewWidth, ViewHeight, SKColorType.Bgra8888, SKAlphaType.Premul));
            using SKCanvas canvas = new SKCanvas(view);
            canvas.DrawBitmap(page, 0, -position);
            DrawOver?.Invoke(canvas, position, captures);
            return Task.FromResult<SKBitmap?>(view);
        }
    }

    /// <summary>Lines of blocks with different widths, like text.</summary>
    private static SKBitmap CreateTextPage()
    {
        SKBitmap page = new SKBitmap(new SKImageInfo(ViewWidth, PageHeight, SKColorType.Bgra8888, SKAlphaType.Premul));
        using SKCanvas canvas = new SKCanvas(page);
        using SKPaint paint = new SKPaint { Color = SKColors.Black };
        Random random = new Random(1);
        canvas.Clear(SKColors.White);

        for (int y = 10; y < PageHeight - 20; y += 20)
        {
            for (int x = 20; x < ViewWidth - 60;)
            {
                int width = random.Next(8, 50);
                canvas.DrawRect(x, y + random.Next(3), width, 9, paint);
                x += width + 6;
            }
        }

        return page;
    }

    /// <summary>A grid where only every ninth row has content, so most distances of a whole row look almost right.</summary>
    private static SKBitmap CreateTablePage()
    {
        SKBitmap page = new SKBitmap(new SKImageInfo(ViewWidth, PageHeight, SKColorType.Bgra8888, SKAlphaType.Premul));
        using SKCanvas canvas = new SKCanvas(page);
        using SKPaint paint = new SKPaint { Color = SKColors.Black };
        Random random = new Random(1);
        canvas.Clear(SKColors.White);

        for (int row = 0; row * 23 < PageHeight; row++)
        {
            canvas.DrawRect(0, row * 23, ViewWidth, 1, paint);

            if (row % 9 == 0)
            {
                canvas.DrawRect(80, row * 23 + 6, random.Next(20, 200), 9, paint);
            }
        }

        return page;
    }

    private static async Task<(ScrollingCaptureStatus Status, SKBitmap Result)> CaptureAsync(PageHost host)
    {
        using ScrollingCaptureManager manager = new ScrollingCaptureManager(new ScrollingCaptureOptions { ShowRegion = false }, host);
        Assert.True(await manager.SelectWindowAsync());
        ScrollingCaptureStatus status = await manager.StartCapture();
        Assert.NotNull(manager.Result);
        return (status, manager.Result.Copy());
    }

    private static void AssertSamePixels(SKBitmap expected, SKBitmap actual, int left, int top, int right, int bottom)
    {
        for (int y = top; y < bottom; y++)
        {
            for (int x = left; x < right; x++)
            {
                if (expected.GetPixel(x, y) != actual.GetPixel(x, y))
                {
                    Assert.Fail($"The pixel at {x}, {y} is {actual.GetPixel(x, y)} instead of {expected.GetPixel(x, y)}.");
                }
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WholePageIsCaptured(bool table)
    {
        using SKBitmap page = table ? CreateTablePage() : CreateTextPage();

        var (status, result) = await CaptureAsync(new PageHost(page));

        using (result)
        {
            Assert.Equal(ScrollingCaptureStatus.Successful, status);
            Assert.Equal(PageHeight, result.Height);
            AssertSamePixels(page, result, 0, 0, ViewWidth, PageHeight);
        }
    }

    [Fact]
    public async Task FixedPopupDoesNotEndTheCaptureAndIsNotRepeated()
    {
        const int popupTop = ViewHeight - 170;
        using SKBitmap page = CreateTextPage();
        using SKPaint paint = new SKPaint { Color = PopupColor };

        var (status, result) = await CaptureAsync(new PageHost(page)
        {
            DrawOver = (canvas, _, _) => canvas.DrawRect(350, popupTop, 220, 150, paint)
        });

        using (result)
        {
            Assert.Equal(ScrollingCaptureStatus.Successful, status);
            Assert.Equal(PageHeight, result.Height);

            // The popup is only left where it was in the last capture.
            int lastPopupTop = PageHeight - ViewHeight + popupTop;
            AssertSamePixels(page, result, 0, 0, ViewWidth, lastPopupTop);
            Assert.Equal(PopupColor, result.GetPixel(400, lastPopupTop + 10));
        }
    }

    [Fact]
    public async Task StickyHeaderIsNotRepeated()
    {
        using SKBitmap page = CreateTextPage();
        using SKPaint paint = new SKPaint { Color = HeaderColor };

        var (status, result) = await CaptureAsync(new PageHost(page)
        {
            DrawOver = (canvas, _, _) => canvas.DrawRect(0, 0, ViewWidth, 50, paint)
        });

        using (result)
        {
            Assert.Equal(ScrollingCaptureStatus.Successful, status);
            Assert.Equal(PageHeight, result.Height);
            Assert.Equal(HeaderColor, result.GetPixel(300, 25));
            AssertSamePixels(page, result, 0, 50, ViewWidth, PageHeight);
        }
    }

    [Fact]
    public async Task FixedBackgroundDoesNotEndTheCaptureOrRepeatTheHeader()
    {
        const int contentWidth = 220, headerHeight = 50, flatHeight = 60;
        using SKBitmap page = CreateTextPage();
        using SKBitmap background = new SKBitmap(new SKImageInfo(ViewWidth - contentWidth, ViewHeight, SKColorType.Bgra8888, SKAlphaType.Premul));
        using SKPaint headerPaint = new SKPaint { Color = HeaderColor };

        // A picture that is plain at the top and has detail further down.
        using (SKCanvas canvas = new SKCanvas(background))
        using (SKPaint paint = new SKPaint())
        {
            Random random = new Random(1);
            canvas.Clear(SKColors.DarkSlateGray);

            for (int y = headerHeight + flatHeight; y < ViewHeight; y++)
            {
                for (int x = 0; x < background.Width; x += 12)
                {
                    paint.Color = new SKColor((uint)random.Next() | 0xFF000000);
                    canvas.DrawRect(x, y, 12, 1, paint);
                }
            }
        }

        var (status, result) = await CaptureAsync(new PageHost(page)
        {
            DrawOver = (canvas, _, _) =>
            {
                canvas.DrawBitmap(background, contentWidth, 0);
                canvas.DrawRect(0, 0, ViewWidth, headerHeight, headerPaint);
            }
        });

        using (result)
        {
            Assert.Equal(ScrollingCaptureStatus.Successful, status);
            Assert.Equal(PageHeight, result.Height);
            AssertSamePixels(page, result, 0, headerHeight, contentWidth, PageHeight);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    public async Task BarsStayOutOfTheContentWhenTheScrollDistanceVaries(int seed)
    {
        const int contentWidth = 220, headerHeight = 50, taskbarHeight = 30;
        Random random = new Random(seed);
        using SKBitmap page = CreateTextPage();
        using SKBitmap background = new SKBitmap(new SKImageInfo(ViewWidth - contentWidth, ViewHeight, SKColorType.Bgra8888, SKAlphaType.Premul));
        using SKPaint barPaint = new SKPaint { Color = HeaderColor };

        // A picture with plain and detailed bands, so the amount of content that stays in place is very different from row to row.
        using (SKCanvas canvas = new SKCanvas(background))
        using (SKPaint paint = new SKPaint())
        {
            canvas.Clear(SKColors.DarkSlateGray);

            for (int y = 0, height; y < ViewHeight; y += height)
            {
                height = random.Next(10, 80);
                int left = random.Next(3) == 0 ? background.Width : random.Next(background.Width);

                for (int row = y; row < y + height; row++)
                {
                    for (int x = left; x < background.Width; x += 12)
                    {
                        paint.Color = new SKColor((uint)random.Next() | 0xFF000000);
                        canvas.DrawRect(x, row, 12, 1, paint);
                    }
                }
            }
        }

        int[] distances = Enumerable.Range(0, 100).Select(_ => random.Next(20, 300)).ToArray();

        var (status, result) = await CaptureAsync(new PageHost(page)
        {
            ScrollDistance = wheelEvent => distances[wheelEvent],
            DrawOver = (canvas, _, _) =>
            {
                canvas.DrawBitmap(background, contentWidth, 0);
                canvas.DrawRect(0, 0, ViewWidth, headerHeight, barPaint);
                canvas.DrawRect(0, ViewHeight - taskbarHeight, ViewWidth, taskbarHeight, barPaint);
            }
        });

        using (result)
        {
            Assert.Equal(ScrollingCaptureStatus.Successful, status);
            Assert.Equal(PageHeight, result.Height);
            AssertSamePixels(page, result, 0, headerHeight, contentWidth, PageHeight - taskbarHeight);
        }
    }

    [Fact]
    public async Task AnimationsDoNotEndTheCapture()
    {
        using SKBitmap page = CreateTextPage();

        var (status, result) = await CaptureAsync(new PageHost(page)
        {
            DrawOver = (canvas, position, capture) =>
            {
                Random random = new Random(capture);
                using SKPaint paint = new SKPaint();

                // A video that scrolls with the page and changes all the time.
                for (int y = 60; y < 260; y += 10)
                {
                    paint.Color = new SKColor((uint)random.Next() | 0xFF000000);
                    canvas.DrawRect(60, y - position, 260, 10, paint);
                }

                // Snow in front of the page, which also moves at the end of the page.
                paint.Color = SKColors.Gray;

                for (int i = 0; i < 25; i++)
                {
                    canvas.DrawRect(random.Next(ViewWidth), random.Next(ViewHeight), 4, 4, paint);
                }
            }
        });

        using (result)
        {
            Assert.Equal(ScrollingCaptureStatus.Successful, status);
            Assert.Equal(PageHeight, result.Height);
        }
    }

    [Fact]
    public async Task MovingPicturesAreNotCutInTwo()
    {
        const int left = 60, width = 260, height = 150;
        int[] tops = [150, 560, 800, 1210, 1660, 2050];
        using SKBitmap page = CreateTextPage();

        var (status, result) = await CaptureAsync(new PageHost(page)
        {
            DrawOver = (canvas, position, capture) =>
            {
                using SKPaint paint = new SKPaint();

                foreach (int top in tops)
                {
                    for (int row = 0; row < height; row++)
                    {
                        // Red tells which capture the row comes from.
                        paint.Color = new SKColor((byte)capture, (byte)(row * 7), 128);
                        canvas.DrawRect(left, top + row - position, width, 1, paint);
                    }
                }
            }
        });

        using (result)
        {
            Assert.Equal(ScrollingCaptureStatus.Successful, status);
            Assert.Equal(PageHeight, result.Height);
            AssertSamePixels(page, result, left + width, 0, ViewWidth, PageHeight);

            foreach (int top in tops)
            {
                Assert.Single(Enumerable.Range(top, height).Select(y => result.GetPixel(left, y).Red).Distinct());
            }
        }
    }

    [Fact]
    public async Task PageThatStandsStillForAMomentIsCapturedToTheEnd()
    {
        using SKBitmap page = CreateTextPage();

        var (status, result) = await CaptureAsync(new PageHost(page) { IgnoredWheelEvent = 4 });

        using (result)
        {
            Assert.Equal(ScrollingCaptureStatus.Successful, status);
            Assert.Equal(PageHeight, result.Height);
            AssertSamePixels(page, result, 0, 0, ViewWidth, PageHeight);
        }
    }
}
