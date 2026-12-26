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

using SkiaSharp;
using System;
using System.Numerics;
using System.Runtime.InteropServices;

namespace ShareX.ScreenCaptureLib
{
    internal enum ScrollingCaptureStitchResult
    {
        /// <summary>The frame was joined to the result at a position that was found in the images.</summary>
        Appended,
        /// <summary>No position was found, so the frame was joined using the previous scroll distance.</summary>
        Guessed,
        /// <summary>The content is where it was in the previous frame.</summary>
        NotMoved,
        /// <summary>The frame could not be joined to the result.</summary>
        NoMatch
    }

    /// <summary>
    /// Joins captures of a region that is being scrolled. Rows are compared in short segments and every segment votes for a scroll distance,
    /// so content that does not scroll with the page (popups, sticky headers, videos, animations) is outvoted instead of ending the capture.
    /// </summary>
    internal sealed class ScrollingCaptureStitcher
    {
        private const int SegmentWidth = 16;
        private const int MaxSegmentsPerRow = 96;
        private const int MinVotes = 12;
        private const double MinShare = 0.1;
        private const double ClearShare = 0.5;
        private const int MaxConsecutiveGuesses = 8;
        private const int OverlayPadding = 16;

        private ulong[] previousSegments = [];
        private int frameWidth, frameHeight, segmentsPerRow;
        private int lastOffset, lastSeam, consecutiveGuesses;
        private bool avoidOverlays;

        /// <summary>Starts a new result from the first frame.</summary>
        public SKBitmap Start(SKBitmap frame, bool avoidOverlays = true)
        {
            this.avoidOverlays = avoidOverlays;
            frameWidth = frame.Width;
            frameHeight = frame.Height;
            lastOffset = 0;
            lastSeam = 0;
            consecutiveGuesses = 0;
            previousSegments = ReadSegments(frame);

            return frame.Copy();
        }

        /// <summary>Joins the next frame to the result. <paramref name="newResult"/> is null when there is nothing to add.</summary>
        public ScrollingCaptureStitchResult Append(SKBitmap result, SKBitmap frame, out SKBitmap? newResult)
        {
            newResult = null;

            // Each capture is clipped to the current screen, so a display that changes size mid-capture gives a frame that cannot be joined.
            if (frame.Width != frameWidth || frame.Height != frameHeight || result.Width != frameWidth || result.Height < frameHeight)
            {
                return ScrollingCaptureStitchResult.NoMatch;
            }

            ulong[] segments = ReadSegments(frame);
            int offset = FindScrollOffset(previousSegments, segments, out bool notMoved);
            ScrollingCaptureStitchResult stitchResult = ScrollingCaptureStitchResult.Appended;

            if (notMoved)
            {
                // The next frame is compared with the last one that was joined, so nothing is lost if it did move a little.
                return ScrollingCaptureStitchResult.NotMoved;
            }

            if (offset > 0)
            {
                consecutiveGuesses = 0;
            }
            else if (lastOffset > 0 && consecutiveGuesses < MaxConsecutiveGuesses)
            {
                offset = lastOffset;
                consecutiveGuesses++;
                stitchResult = ScrollingCaptureStitchResult.Guessed;
            }
            else
            {
                return ScrollingCaptureStitchResult.NoMatch;
            }

            int seam = FindSeam(previousSegments, segments, offset);
            int resultRows = result.Height - frameHeight + offset + seam;

            newResult = new SKBitmap(new SKImageInfo(result.Width, result.Height + offset, result.ColorType, result.AlphaType));

            using (SKCanvas canvas = new SKCanvas(newResult))
            using (SKPaint paint = new SKPaint { BlendMode = SKBlendMode.Src })
            {
                SKRect kept = SKRect.Create(0, 0, result.Width, resultRows);
                canvas.DrawBitmap(result, kept, kept, paint);
                canvas.DrawBitmap(frame, SKRect.Create(0, seam, frameWidth, frameHeight - seam),
                    SKRect.Create(0, resultRows, frameWidth, frameHeight - seam), paint);
            }

            previousSegments = segments;
            lastOffset = offset;
            lastSeam = seam;

            return stitchResult;
        }

        /// <summary>Returns how many pixels the content moved up between two frames, or 0 when that is unknown.</summary>
        private int FindScrollOffset(ulong[] previous, ulong[] current, out bool notMoved)
        {
            int columns = segmentsPerRow;
            int equalSegments = 0;

            // Only segments that changed since the previous frame and differ from the row above say anything about the distance.
            // Everything else is set to 0, which no real segment has, so it never gets a vote.
            ulong[] voters = new ulong[current.Length];
            int[] votersAbove = new int[frameHeight + 1];
            int votersCount = 0;

            for (int y = 0; y < frameHeight; y++)
            {
                for (int i = y * columns; i < (y + 1) * columns; i++)
                {
                    if (current[i] == previous[i])
                    {
                        equalSegments++;
                    }
                    else if (y > 0 && current[i] != current[i - columns])
                    {
                        voters[i] = current[i];
                        votersCount++;
                    }
                }

                votersAbove[y + 1] = votersCount;
            }

            int maxOffset = frameHeight - Math.Max(1, frameHeight / 10);
            int[] votes = new int[maxOffset + 1];
            int bestOffset = 0;

            for (int offset = 1; offset <= maxOffset; offset++)
            {
                int length = (frameHeight - offset) * columns;
                votes[offset] = CountEqual(voters.AsSpan(0, length), previous.AsSpan(offset * columns, length));

                if (votes[offset] > votes[bestOffset])
                {
                    bestOffset = offset;
                }
            }

            // Repeating content such as a table gets many votes at several distances, and more of them at short distances where the frames
            // overlap more. The right distance is the one where the largest share of the votes in the overlap agrees.
            int requiredVotes = Math.Max(MinVotes, votes[bestOffset] / 2);
            double bestShare = 0;

            for (int offset = 1; offset <= maxOffset; offset++)
            {
                if (votes[offset] >= requiredVotes && GetShare(offset) > bestShare)
                {
                    bestShare = GetShare(offset);
                    bestOffset = offset;
                }
            }

            // Content that scrolled agrees on its distance. Next to a video it still gets far more votes there than at any other distance.
            // With few votes, the content that stayed in place must not speak against it, because that is the end of the page with some animation.
            int[] sortedVotes = (int[])votes.Clone();
            Array.Sort(sortedVotes);
            bool isClear = bestShare >= ClearShare || votes[bestOffset] >= sortedVotes[sortedVotes.Length / 2] * 20L + current.Length / 500;

            if (isClear || (bestShare >= MinShare && CountContradictions(previous, current, bestOffset) <= votes[bestOffset] * 5L))
            {
                notMoved = false;

                // The scroll step is usually the same every time, so prefer the previous distance when it fits equally well.
                if (lastOffset > 0 && lastOffset <= maxOffset && votes[lastOffset] >= requiredVotes && GetShare(lastOffset) >= bestShare * 0.995)
                {
                    return lastOffset;
                }

                return bestOffset;
            }

            double GetShare(int offset) => (double)votes[offset] / votersAbove[frameHeight - offset];

            notMoved = equalSegments >= current.Length / 2;

            return 0;
        }

        /// <summary>Counts the segments with detail that stayed in place although the content is assumed to have moved.</summary>
        private long CountContradictions(ulong[] previous, ulong[] current, int offset)
        {
            int columns = segmentsPerRow;
            long count = 0;

            for (int i = columns; i < (frameHeight - offset) * columns; i++)
            {
                if (current[i] == previous[i] && current[i] != current[i - columns] && current[i] != previous[i + offset * columns])
                {
                    count++;
                }
            }

            return count;
        }

        /// <summary>
        /// Returns the first row of the new frame to use. Rows below the seam are replaced by the next frame, except for the first
        /// <paramref name="offset"/> rows which stay in the result, so the seam is placed where those rows are not covered by an overlay.
        /// </summary>
        private int FindSeam(ulong[] previous, ulong[] current, int offset)
        {
            int maxSeam = frameHeight - offset;
            int defaultSeam = Math.Max(0, maxSeam - Math.Max(50, frameHeight / 10));

            if (!avoidOverlays)
            {
                return defaultSeam;
            }

            long[] overlaySum = GetOverlaySum(previous, current, offset);
            long[] cost = new long[maxSeam + 1];
            long lowestCost = long.MaxValue;

            // A higher seam keeps fewer rows of the previous frame, so the seams are only comparable over the same number of rows of the result:
            // the rows of the previous frame down to the seam, and after them the rows that every later frame adds at this seam.
            long comparedRows = frameHeight * 2L;

            for (int seam = 0; seam <= maxSeam; seam++)
            {
                int end = seam + offset;
                long previousOverlay = overlaySum[end] - overlaySum[lastSeam];
                long addedOverlay = overlaySum[end] - overlaySum[seam];

                cost[seam] = previousOverlay + addedOverlay * (comparedRows - (end - lastSeam)) / offset;
                lowestCost = Math.Min(lowestCost, cost[seam]);
            }

            long acceptedCost = lowestCost + comparedRows * segmentsPerRow / 1000;

            for (int distance = 0; distance <= maxSeam; distance++)
            {
                if (defaultSeam - distance >= 0 && cost[defaultSeam - distance] <= acceptedCost)
                {
                    return defaultSeam - distance;
                }

                if (defaultSeam + distance <= maxSeam && cost[defaultSeam + distance] <= acceptedCost)
                {
                    return defaultSeam + distance;
                }
            }

            return defaultSeam;
        }

        /// <summary>Returns the running total, by row, of segments that belong to something that does not scroll with the content.</summary>
        private long[] GetOverlaySum(ulong[] previous, ulong[] current, int offset)
        {
            int columns = segmentsPerRow;
            int distance = offset * columns;
            int[] overlay = new int[frameHeight];
            bool[] isOverlay = new bool[current.Length];

            // Content that scrolled was further down in the previous frame, and what was here before is now further up. A segment that is where it
            // was, and is found in neither of those places, belongs to an overlay.
            for (int i = 0; i < current.Length; i++)
            {
                bool hasAbove = i >= distance;
                bool hasBelow = i + distance < current.Length;

                isOverlay[i] = current[i] == previous[i] && (hasAbove || hasBelow) &&
                    (!hasAbove || previous[i] != current[i - distance]) && (!hasBelow || current[i] != previous[i + distance]);
            }

            for (int i = 0; i < current.Length; i++)
            {
                // A plain overlay that is taller than the distance is found in one of the places, so the other one is enough,
                // unless that place is covered by an overlay itself.
                if (isOverlay[i] || (current[i] == previous[i] &&
                    ((i >= distance && previous[i] != current[i - distance] && !isOverlay[i - distance]) ||
                    (i + distance < current.Length && current[i] != previous[i + distance] && !isOverlay[i + distance]))))
                {
                    overlay[i / columns]++;
                }
            }

            long[] sum = new long[frameHeight + 1];

            for (int y = 0; y < frameHeight; y++)
            {
                int rowOverlay = 0;

                // Overlays usually have a shadow or a border without detail, so keep some distance to them.
                for (int near = Math.Max(0, y - OverlayPadding); near <= Math.Min(frameHeight - 1, y + OverlayPadding); near++)
                {
                    rowOverlay = Math.Max(rowOverlay, overlay[near]);
                }

                sum[y + 1] = sum[y] + rowOverlay;
            }

            return sum;
        }

        private static int CountEqual(ReadOnlySpan<ulong> first, ReadOnlySpan<ulong> second)
        {
            ReadOnlySpan<Vector<ulong>> firstVectors = MemoryMarshal.Cast<ulong, Vector<ulong>>(first);
            ReadOnlySpan<Vector<ulong>> secondVectors = MemoryMarshal.Cast<ulong, Vector<ulong>>(second);
            Vector<ulong> total = Vector<ulong>.Zero;

            for (int i = 0; i < firstVectors.Length; i++)
            {
                // Equal elements are all ones, which is -1.
                total -= Vector.Equals(firstVectors[i], secondVectors[i]);
            }

            int count = (int)Vector.Sum(total);

            for (int i = firstVectors.Length * Vector<ulong>.Count; i < first.Length; i++)
            {
                if (first[i] == second[i])
                {
                    count++;
                }
            }

            return count;
        }

        /// <summary>Reduces every row to one value for each segment. The sides are left out because of scroll bars and window borders.</summary>
        private ulong[] ReadSegments(SKBitmap frame)
        {
            int sideOffset = Math.Min(Math.Max(50, frameWidth / 20), frameWidth / 3);
            int available = Math.Max(1, (frameWidth - sideOffset * 2) / SegmentWidth);
            segmentsPerRow = Math.Min(available, MaxSegmentsPerRow);

            ulong[] segments = new ulong[frameHeight * segmentsPerRow];

            // Captures are 32 bit.
            ReadOnlySpan<uint> pixels = MemoryMarshal.Cast<byte, uint>(frame.GetPixelSpan());
            int stride = frame.RowBytes / sizeof(uint);

            for (int y = 0; y < frameHeight; y++)
            {
                ReadOnlySpan<uint> row = pixels.Slice(y * stride, frameWidth);

                for (int i = 0; i < segmentsPerRow; i++)
                {
                    int x = sideOffset + (int)((long)i * available / segmentsPerRow) * SegmentWidth;
                    ulong hash = 14695981039346656037;

                    foreach (uint pixel in row.Slice(x, Math.Min(SegmentWidth, frameWidth - x)))
                    {
                        hash = (hash ^ pixel) * 1099511628211;
                        hash ^= hash >> 32;
                    }

                    segments[y * segmentsPerRow + i] = hash | 1;
                }
            }

            return segments;
        }
    }
}
