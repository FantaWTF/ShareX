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
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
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
        private const int BlockHeight = 12;
        private const int OverlayPadding = 16;
        private const int OverlayFrames = 4;
        private const int BackgroundFrames = 10;
        private const int OverlayWeight = 480;
        private const int PossibleOverlayWeight = 120;
        private const int BackgroundWeight = 4;
        private const int ChangedWeight = 2;
        private const int DistanceWeight = 6;
        private const int BarWeight = 8;

        private ulong[] previousSegments = [];
        private ulong[] resultSegments = [];
        private byte[] stillFrames = [];
        private bool[] isOverlay = [];
        private bool[] hasScrolled = [];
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
            resultSegments = (ulong[])previousSegments.Clone();
            stillFrames = new byte[previousSegments.Length];
            isOverlay = new bool[previousSegments.Length];
            hasScrolled = new bool[previousSegments.Length];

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

            // Keep track of what the last rows of the result show, which is not always the previous frame.
            int seamSegment = seam * segmentsPerRow;
            resultSegments.AsSpan(offset * segmentsPerRow, seamSegment).CopyTo(resultSegments);
            segments.AsSpan(seamSegment).CopyTo(resultSegments.AsSpan(seamSegment));

            previousSegments = segments;
            lastOffset = offset;
            lastSeam = seam;

            return stitchResult;
        }

        /// <summary>Returns how many pixels the content moved up between two frames, or 0 when that is unknown.</summary>
        private int FindScrollOffset(ulong[] previous, ulong[] current, out bool notMoved)
        {
            notMoved = false;
            int blockOffset = FindScrollOffsetFromBlocks(previous, current, out bool isCertain);

            if (isCertain)
            {
                return blockOffset;
            }

            int columns = segmentsPerRow;
            int equalSegments = 0;

            // Only segments that changed since the previous frame and differ from the row above say anything about the distance.
            // Everything else is set to 0, which no real segment has, so it never gets a vote.
            ulong[] voters = new ulong[current.Length];

            for (int i = 0; i < current.Length; i++)
            {
                if (current[i] == previous[i])
                {
                    equalSegments++;
                }
                else if (i >= columns && current[i] != current[i - columns])
                {
                    voters[i] = current[i];
                }
            }

            int[] votersAbove = new int[frameHeight + 1];

            for (int y = 0; y < frameHeight; y++)
            {
                votersAbove[y + 1] = votersAbove[y] + columns - voters.AsSpan(y * columns, columns).Count(0UL);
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
            bool isClear = votes[bestOffset] >= current.Length / 500 && (bestShare >= ClearShare || votes[bestOffset] >= sortedVotes[sortedVotes.Length / 2] * 20L);

            if (isClear || (bestShare >= MinShare && CountContradictions(previous, current, bestOffset) <= votes[bestOffset] * 5L))
            {
                if (blockOffset > 0)
                {
                    return blockOffset;
                }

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

        /// <summary>
        /// Returns how many pixels the content moved up, using blocks of <see cref="BlockHeight"/> rows that are found in only a few places of the
        /// previous frame. Repeating content such as the lines of a table looks the same at many distances, but it hardly has such blocks.
        /// Returns 0 when there are too few of them to tell.
        /// </summary>
        private int FindScrollOffsetFromBlocks(ulong[] previous, ulong[] current, out bool isCertain)
        {
            int columns = segmentsPerRow;
            ulong[] previousBlocks = ReadBlocks(previous);
            ulong[] currentBlocks = ReadBlocks(current);
            Dictionary<ulong, (int Count, int First, int Second)> positions = new();

            for (int i = 0; i < currentBlocks.Length; i++)
            {
                if (currentBlocks[i] != 0 && currentBlocks[i] != previousBlocks[i])
                {
                    positions.TryAdd(currentBlocks[i], default);
                }
            }

            for (int i = 0; i < previousBlocks.Length; i++)
            {
                ref var position = ref CollectionsMarshal.GetValueRefOrNullRef(positions, previousBlocks[i]);

                if (!Unsafe.IsNullRef(ref position))
                {
                    position = position.Count == 0 ? (1, i, 0) : (position.Count + 1, position.First, i);
                }
            }

            int[] votes = new int[frameHeight];

            for (int i = 0; i < currentBlocks.Length; i++)
            {
                if (currentBlocks[i] != 0 && currentBlocks[i] != previousBlocks[i] && positions[currentBlocks[i]] is { Count: 1 or 2 } position)
                {
                    votes[Math.Max(0, (position.First - i) / columns)]++;

                    if (position.Count == 2)
                    {
                        votes[Math.Max(0, (position.Second - i) / columns)]++;
                    }
                }
            }

            votes[0] = 0;
            int bestOffset = Array.IndexOf(votes, votes.Max());
            int bestVotes = votes[bestOffset];
            votes[bestOffset] = 0;

            if (bestVotes < MinVotes || bestVotes < votes.Max() * 1.2)
            {
                isCertain = false;
                return 0;
            }

            // When the page stands still, something animated may agree on a distance as well, but then there is far more detail that did not move.
            isCertain = bestVotes >= current.Length / 500 && CountContradictions(previous, current, bestOffset) <= bestVotes * 20L;

            return bestOffset;
        }

        /// <summary>Returns a value for every block of two segments by <see cref="BlockHeight"/> rows, or 0 where the block has little detail.</summary>
        private ulong[] ReadBlocks(ulong[] segments)
        {
            int columns = segmentsPerRow;
            ulong[] blocks = new ulong[Math.Max(0, (frameHeight - BlockHeight + 1) * columns)];

            for (int i = 0; i < blocks.Length; i++)
            {
                int column = i % columns;
                int next = column + 1 < columns ? 1 : 0;
                ulong hash = (ulong)column + 1;
                int changes = 0;

                for (int row = 0; row < BlockHeight; row++)
                {
                    int segment = i + row * columns;
                    hash = (hash ^ segments[segment]) * 1099511628211;
                    hash ^= hash >> 32;
                    hash = (hash ^ segments[segment + next]) * 1099511628211;
                    hash ^= hash >> 32;

                    if (row > 0 && (segments[segment] != segments[segment - columns] || segments[segment + next] != segments[segment + next - columns]))
                    {
                        changes++;
                    }
                }

                blocks[i] = changes >= BlockHeight / 4 ? hash | 1 : 0;
            }

            return blocks;
        }

        /// <summary>
        /// Counts the segments with detail that stayed in place although the content is assumed to have moved. What is already known to stay in place is left out.
        /// </summary>
        private long CountContradictions(ulong[] previous, ulong[] current, int offset)
        {
            int columns = segmentsPerRow;
            long count = 0;

            for (int i = columns; i < (frameHeight - offset) * columns; i++)
            {
                if (current[i] == previous[i] && !isOverlay[i] && current[i] != current[i - columns] && current[i] != previous[i + offset * columns])
                {
                    count++;
                }
            }

            return count;
        }

        /// <summary>
        /// Returns the first row of the new frame to use. Rows below the seam are replaced by the next frame, except for the first
        /// <paramref name="offset"/> rows which stay in the result, so the seam is placed where those rows are not covered by an overlay.
        /// Of those seams, one next to content that is the same in the result is preferred, because a video would be cut in two.
        /// </summary>
        private int FindSeam(ulong[] previous, ulong[] current, int offset)
        {
            int maxSeam = frameHeight - offset;

            if (!avoidOverlays)
            {
                return Math.Max(0, maxSeam - Math.Max(50, frameHeight / 10));
            }

            // Toolbars are at the top and popups are usually at the bottom, so the middle is the best place until more is known.
            int defaultSeam = maxSeam / 2;

            long[] overlaySum = GetOverlaySum(previous, current, offset);
            int[] changedSegments = GetChangedSegments(previous, current, offset);
            int bestSeam = defaultSeam;
            double lowestCost = double.MaxValue;

            // A higher seam keeps fewer rows of the previous frame, so the seams are only comparable over the same number of rows of the result:
            // the rows of the previous frame down to the seam, and after them the rows that every later frame adds at this seam.
            long comparedRows = frameHeight * 2L;

            for (int seam = 0; seam <= maxSeam; seam++)
            {
                int end = seam + offset;
                long previousOverlay = overlaySum[end] - overlaySum[lastSeam];
                long addedOverlay = overlaySum[end] - overlaySum[seam];
                double overlay = previousOverlay + (double)addedOverlay * (comparedRows - (end - lastSeam)) / offset;
                int changed = 0;

                for (int y = Math.Max(0, seam - OverlayPadding); y < Math.Min(maxSeam, seam + OverlayPadding); y++)
                {
                    changed = Math.Max(changed, changedSegments[y]);
                }

                // The seam is moved further to avoid cutting something wide than something small, and overlays count by how much of them each frame adds.
                // Close to the top or the bottom there may be an overlay that is not known yet, so a long distance costs more.
                double distance = Math.Abs(seam - defaultSeam);
                double cost = distance + distance * distance * DistanceWeight / frameHeight + (overlay / comparedRows * offset + (double)changed * ChangedWeight * frameHeight) / segmentsPerRow;

                if (cost < lowestCost)
                {
                    lowestCost = cost;
                    bestSeam = seam;
                }
            }

            return bestSeam;
        }

        /// <summary>
        /// Counts, by row, the segments that differ from the same content in the result, such as in a video. What stays in place is left out.
        /// </summary>
        private int[] GetChangedSegments(ulong[] previous, ulong[] current, int offset)
        {
            int columns = segmentsPerRow;
            int distance = offset * columns;
            int[] changed = new int[frameHeight - offset];

            for (int i = 0; i < changed.Length * columns; i++)
            {
                if (current[i] != resultSegments[i + distance] && current[i] != previous[i])
                {
                    changed[i / columns]++;
                }
            }

            return changed;
        }

        /// <summary>Returns the running total, by row, of segments that belong to something that does not scroll with the content.</summary>
        private long[] GetOverlaySum(ulong[] previous, ulong[] current, int offset)
        {
            int columns = segmentsPerRow;
            int distance = offset * columns;
            int[] overlay = new int[frameHeight];

            for (int i = 0; i < current.Length; i++)
            {
                if (current[i] != previous[i])
                {
                    stillFrames[i] = 0;
                    isOverlay[i] = false;
                    hasScrolled[i] = true;
                }
                else
                {
                    stillFrames[i] = (byte)Math.Min(stillFrames[i] + 1, BackgroundFrames);

                    // Content that scrolled was further down in the previous frame, and what was here before is now further up. A segment that is
                    // where it was, and is found in neither of those places, belongs to an overlay for as long as it stays the same.
                    bool hasAbove = i >= distance;
                    bool hasBelow = i + distance < current.Length;

                    isOverlay[i] |= (hasAbove || hasBelow) &&
                        (!hasAbove || previous[i] != current[i - distance]) && (!hasBelow || current[i] != previous[i + distance]);
                }
            }

            for (int i = 0; i < current.Length; i++)
            {
                // Content was seen where the background is, so what stays in place there counts less than an overlay, which was never uncovered.
                // A plain overlay looks the same further up or down, so what stays in place for some frames counts as well.
                if (hasScrolled[i])
                {
                    overlay[i / columns] += stillFrames[i] >= BackgroundFrames ? BackgroundWeight : 0;
                }
                else if (stillFrames[i] >= OverlayFrames)
                {
                    overlay[i / columns] += OverlayWeight;
                }
                else if (isOverlay[i])
                {
                    // It may still turn out to be background.
                    overlay[i / columns] += PossibleOverlayWeight;
                }
            }

            // A bar at the top or the bottom, such as a toolbar or the taskbar, hides everything, so avoid it more than a popup.
            for (int y = 0; y < frameHeight && IsBar(y); y++)
            {
                overlay[y] = columns * OverlayWeight * BarWeight;
            }

            for (int y = frameHeight - 1; y >= 0 && IsBar(y); y--)
            {
                overlay[y] = columns * OverlayWeight * BarWeight;
            }

            // Something small in a bar may change, such as a clock.
            bool IsBar(int y)
            {
                int changing = 0;

                for (int i = y * columns; i < (y + 1) * columns; i++)
                {
                    if (hasScrolled[i] && stillFrames[i] < BackgroundFrames)
                    {
                        changing++;
                    }
                }

                return changing <= columns / 25;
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

        /// <summary>Reduces every row to one value for each segment.</summary>
        private ulong[] ReadSegments(SKBitmap frame)
        {
            int available = Math.Max(1, frameWidth / SegmentWidth);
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
                    int x = (int)((long)i * available / segmentsPerRow) * SegmentWidth;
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
