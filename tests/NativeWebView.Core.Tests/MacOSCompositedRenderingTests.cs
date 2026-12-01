using System.Reflection;
using System.Runtime.InteropServices;
using Avalonia;
using NativeWebView.Controls;
using NativeWebView.Core;
using NativeWebView.Interop;
using NativeWebView.Platform.macOS;

namespace NativeWebView.Core.Tests;

public sealed class MacOSCompositedRenderingTests
{
    [Fact]
    public void MacOSCapturePacer_FirstFrameAndChangedFramesAreAccepted_IdenticalFramesAreSuppressed()
    {
        var pacer = new MacOSCapturePacer();

        Assert.True(pacer.ObserveFrame(0x123456789ABCDEF0UL, 1920, 1080, isBgra: true));
        Assert.Equal(0, pacer.UnchangedStreak);

        // Identical consecutive frames are suppressed and advance unchanged streak.
        Assert.False(pacer.ObserveFrame(0x123456789ABCDEF0UL, 1920, 1080, isBgra: true));
        Assert.Equal(1, pacer.UnchangedStreak);
        Assert.False(pacer.ObserveFrame(0x123456789ABCDEF0UL, 1920, 1080, isBgra: true));
        Assert.Equal(2, pacer.UnchangedStreak);

        // Changing hash, dimensions, or pixel format wakes immediately and resets streak.
        Assert.True(pacer.ObserveFrame(0xFEDCBA9876543210UL, 1920, 1080, isBgra: true));
        Assert.Equal(0, pacer.UnchangedStreak);

        Assert.True(pacer.ObserveFrame(0xFEDCBA9876543210UL, 1920, 1081, isBgra: true));
        Assert.True(pacer.ObserveFrame(0xFEDCBA9876543210UL, 1920, 1081, isBgra: false));

        // Zero hash is treated as unhashed and never falsely suppressed.
        Assert.True(pacer.ObserveFrame(0UL, 1920, 1081, isBgra: false));
        Assert.True(pacer.ObserveFrame(0UL, 1920, 1081, isBgra: false));
    }

    [Fact]
    public void MacOSCapturePacer_StepsDownWhenIdle_AndWakesImmediatelyOnActivity()
    {
        var pacer = new MacOSCapturePacer();
        Assert.True(pacer.ObserveFrame(0xA5A5UL, 1280, 720, isBgra: true));

        // Within grace period: uncapped delay remains zero.
        for (var i = 0; i < MacOSCapturePacer.IdleGraceFrames; i++)
            Assert.False(pacer.ObserveFrame(0xA5A5UL, 1280, 720, isBgra: true));
        Assert.Equal(TimeSpan.Zero, pacer.ComputeNextDelay(frameRateLimit: null, TimeSpan.Zero));

        // Enter mild idle tier.
        Assert.False(pacer.ObserveFrame(0xA5A5UL, 1280, 720, isBgra: true));
        Assert.Equal(MacOSCapturePacer.MildIdleInterval, pacer.ComputeNextDelay(frameRateLimit: null, TimeSpan.Zero));

        // Enter moderate idle tier.
        for (var i = pacer.UnchangedStreak; i <= MacOSCapturePacer.MildIdleFrames; i++)
            Assert.False(pacer.ObserveFrame(0xA5A5UL, 1280, 720, isBgra: true));
        Assert.Equal(MacOSCapturePacer.ModerateIdleInterval, pacer.ComputeNextDelay(frameRateLimit: null, TimeSpan.Zero));

        // Enter deep idle tier.
        for (var i = pacer.UnchangedStreak; i <= MacOSCapturePacer.ModerateIdleFrames; i++)
            Assert.False(pacer.ObserveFrame(0xA5A5UL, 1280, 720, isBgra: true));
        Assert.Equal(MacOSCapturePacer.DeepIdleInterval, pacer.ComputeNextDelay(frameRateLimit: null, TimeSpan.Zero));

        // Capture duration is subtracted from idle interval.
        Assert.Equal(TimeSpan.FromMilliseconds(85), pacer.ComputeNextDelay(frameRateLimit: null, TimeSpan.FromMilliseconds(15)));

        // Activity wakes immediately back to zero delay.
        pacer.NotifyActivity();
        Assert.Equal(0, pacer.UnchangedStreak);
        Assert.Equal(TimeSpan.Zero, pacer.ComputeNextDelay(frameRateLimit: null, TimeSpan.Zero));

        // ResetFrameState causes an identical hash to be accepted again.
        pacer.ResetFrameState();
        Assert.True(pacer.ObserveFrame(0xA5A5UL, 1280, 720, isBgra: true));
    }

    [Fact]
    public void MacOSCapturePacer_RespectsCompositedFrameRateLimit()
    {
        var pacer = new MacOSCapturePacer();
        var delayAt10Fps = pacer.ComputeNextDelay(frameRateLimit: 10, TimeSpan.FromMilliseconds(20));
        Assert.Equal(TimeSpan.FromMilliseconds(80), delayAt10Fps);

        // If capture already took longer than the target frame period, no additional delay is added.
        var overdueDelay = pacer.ComputeNextDelay(frameRateLimit: 60, TimeSpan.FromMilliseconds(25));
        Assert.Equal(TimeSpan.Zero, overdueDelay);
    }

    [Fact]
    public void MacOSMetalZeroCopyAlignment_AcceptsPageAlignedEvenAndOddDimensions()
    {
        // 2560x1440 Retina exact page multiple (14,745,600 bytes = 900 * 16384).
        Assert.True(MacOSMetalGpuContext.TryComputeZeroCopyAlignment(
            pointerAddress: (nuint)0x1000_0000u,
            dataLength: 2560L * 1440 * 4,
            width: 2560,
            height: 1440,
            bytesPerRow: 2560 * 4,
            pageSize: 16384,
            minLinearAlignment: 16,
            out var exactAligned));
        Assert.Equal((nuint)(2560L * 1440 * 4), exactAligned);

        // Odd size 2474x1426 with 64-byte padded stride 9984 -> rounds up to 16 KB page boundary.
        Assert.True(MacOSMetalGpuContext.TryComputeZeroCopyAlignment(
            pointerAddress: (nuint)0x266B_C000u,
            dataLength: 9984L * 1426,
            width: 2474,
            height: 1426,
            bytesPerRow: 9984,
            pageSize: 16384,
            minLinearAlignment: 16,
            out var oddAligned));
        Assert.Equal((nuint)14237696u, oddAligned);
        Assert.Equal((nuint)0, oddAligned % 16384);
    }

    [Fact]
    public void MacOSMetalZeroCopyAlignment_RejectsUnalignedOrTruncatedBuffers()
    {
        // Unaligned pointer
        Assert.False(MacOSMetalGpuContext.TryComputeZeroCopyAlignment(
            pointerAddress: (nuint)0x1000_0040u,
            dataLength: 65536,
            width: 64,
            height: 64,
            bytesPerRow: 256,
            pageSize: 16384,
            minLinearAlignment: 16,
            out _));

        // Unaligned bytesPerRow
        Assert.False(MacOSMetalGpuContext.TryComputeZeroCopyAlignment(
            pointerAddress: (nuint)0x1000_0000u,
            dataLength: 65536,
            width: 65,
            height: 64,
            bytesPerRow: 260,
            pageSize: 16384,
            minLinearAlignment: 16,
            out _));

        // Truncated buffer
        Assert.False(MacOSMetalGpuContext.TryComputeZeroCopyAlignment(
            pointerAddress: (nuint)0x1000_0000u,
            dataLength: 256 * 63,
            width: 64,
            height: 64,
            bytesPerRow: 256,
            pageSize: 16384,
            minLinearAlignment: 16,
            out _));

        // Stride smaller than width * 4
        Assert.False(MacOSMetalGpuContext.TryComputeZeroCopyAlignment(
            pointerAddress: (nuint)0x1000_0000u,
            dataLength: 65536,
            width: 64,
            height: 64,
            bytesPerRow: 240,
            pageSize: 16384,
            minLinearAlignment: 16,
            out _));
    }

    [Fact]
    public void MacOSRawSnapshot_SparseContentHash_DetectsPixelAndDimensionChanges()
    {
        const int width = 128;
        const int height = 96;
        const int stride = 576; // Padded beyond 128 * 4 = 512.
        var buffer = new byte[stride * height];
        var pinned = GCHandle.Alloc(buffer, GCHandleType.Pinned);
        try
        {
            var addr = pinned.AddrOfPinnedObject();
            var h1 = MacOSRawSnapshot.ComputeSparseContentHash(addr, buffer.Length, width, height, stride);
            var h2 = MacOSRawSnapshot.ComputeSparseContentHash(addr, buffer.Length, width, height, stride);
            Assert.NotEqual(0UL, h1);
            Assert.Equal(h1, h2);

            // Mutate a sampled center pixel.
            var sampleX = (width * 9) / 16;
            var sampleY = (height * 9) / 16;
            buffer[sampleY * stride + sampleX * 4] = 0x7F;
            var h3 = MacOSRawSnapshot.ComputeSparseContentHash(addr, buffer.Length, width, height, stride);
            Assert.NotEqual(h1, h3);

            // Different dimensions yield a different hash.
            var hDiffDims = MacOSRawSnapshot.ComputeSparseContentHash(addr, buffer.Length, width - 1, height, stride);
            Assert.NotEqual(h3, hDiffDims);

            // Truncated buffer safely returns 0 without over-reading.
            Assert.Equal(0UL, MacOSRawSnapshot.ComputeSparseContentHash(addr, stride * (height - 2), width, height, stride));
        }
        finally
        {
            pinned.Free();
        }

        Assert.Equal(0UL, MacOSRawSnapshot.ComputeSparseContentHash(0, 1024, 16, 16, 64));
    }

    [Fact]
    public void MacOSRawSnapshot_HasPixelDifference_DetectsSinglePixelChangeAnywhereAndCachesOffset()
    {
        const int width = 256;
        const int height = 128;
        const int stride = width * 4;
        var prev = new byte[stride * height];
        var curr = new byte[stride * height];
        var prevHandle = GCHandle.Alloc(prev, GCHandleType.Pinned);
        var currHandle = GCHandle.Alloc(curr, GCHandleType.Pinned);
        try
        {
            var prevPtr = prevHandle.AddrOfPinnedObject();
            var currPtr = currHandle.AddrOfPinnedObject();
            var lastDiffOffset = 0;

            // Identical buffers report no difference.
            Assert.False(MacOSRawSnapshot.HasPixelDifference(
                prevPtr, prev.Length, width, height, stride, true,
                currPtr, curr.Length, width, height, stride, true,
                ref lastDiffOffset));

            // Single 1-pixel change at an arbitrary off-grid position (e.g. x=19, y=73) is always detected.
            var byteOffset = 73 * stride + 19 * 4 + 1;
            curr[byteOffset] = 0x42;
            Assert.True(MacOSRawSnapshot.HasPixelDifference(
                prevPtr, prev.Length, width, height, stride, true,
                currPtr, curr.Length, width, height, stride, true,
                ref lastDiffOffset));
            Assert.Equal(byteOffset, lastDiffOffset);

            // Subsequent frame changing near the cached hint offset hits the fast path cleanly.
            curr[byteOffset] = 0x99;
            Assert.True(MacOSRawSnapshot.HasPixelDifference(
                prevPtr, prev.Length, width, height, stride, true,
                currPtr, curr.Length, width, height, stride, true,
                ref lastDiffOffset));

            // Restoring exact match reports no difference again.
            curr[byteOffset] = 0x00;
            Assert.False(MacOSRawSnapshot.HasPixelDifference(
                prevPtr, prev.Length, width, height, stride, true,
                currPtr, curr.Length, width, height, stride, true,
                ref lastDiffOffset));

            // Dimension or format change always reports difference and resets hint offset.
            Assert.True(MacOSRawSnapshot.HasPixelDifference(
                prevPtr, prev.Length, width, height, stride, true,
                currPtr, curr.Length, width, height, stride, false,
                ref lastDiffOffset));
            Assert.Equal(0, lastDiffOffset);
        }
        finally
        {
            prevHandle.Free();
            currHandle.Free();
        }
    }

    [Fact]
    public void MacOSCapturePacer_ObserveFrameChanged_TracksExactTransitions()
    {
        var pacer = new MacOSCapturePacer();
        Assert.True(pacer.ObserveFrameChanged(changed: false)); // First frame always presented
        Assert.False(pacer.ObserveFrameChanged(changed: false));
        Assert.Equal(1, pacer.UnchangedStreak);
        Assert.True(pacer.ObserveFrameChanged(changed: true));
        Assert.Equal(0, pacer.UnchangedStreak);
    }

    [Fact]
    public void MacOSUnderlayHost_ComputeUnderlayGeometry_HandlesUnclippedAndViewportClippedBounds()
    {
        // Unclipped control at (20, 80) with size 1000x700.
        Assert.True(MacOSUnderlayHost.TryComputeUnderlayGeometry(
            originInTopLevelX: 20,
            originInTopLevelY: 80,
            fullWidth: 1000,
            fullHeight: 700,
            effectiveViewport: null,
            out var unclipped));
        Assert.Equal(20, unclipped.ContainerTopLevelX);
        Assert.Equal(80, unclipped.ContainerTopLevelY);
        Assert.Equal(1000, unclipped.ContainerWidth);
        Assert.Equal(700, unclipped.ContainerHeight);
        Assert.Equal(0, unclipped.ChildOffsetX);
        Assert.Equal(0, unclipped.ChildOffsetY);
        Assert.Equal(1000, unclipped.ChildWidth);
        Assert.Equal(700, unclipped.ChildHeight);

        // Top 120 DIPs scrolled off-screen (e.g. inside ScrollViewer): bottom aligns at Y=0 in non-flipped NSView.
        Assert.True(MacOSUnderlayHost.TryComputeUnderlayGeometry(
            originInTopLevelX: 20,
            originInTopLevelY: -40,
            fullWidth: 1000,
            fullHeight: 700,
            effectiveViewport: new Avalonia.Rect(0, 120, 1000, 580),
            out var topClipped));
        Assert.Equal(20, topClipped.ContainerTopLevelX);
        Assert.Equal(80, topClipped.ContainerTopLevelY);
        Assert.Equal(1000, topClipped.ContainerWidth);
        Assert.Equal(580, topClipped.ContainerHeight);
        Assert.Equal(0, topClipped.ChildOffsetX);
        Assert.Equal(0, topClipped.ChildOffsetY);

        // Bottom 150 DIPs and left 50 DIPs clipped: child shifts (-50, -150) inside container.
        Assert.True(MacOSUnderlayHost.TryComputeUnderlayGeometry(
            originInTopLevelX: 10,
            originInTopLevelY: 100,
            fullWidth: 1000,
            fullHeight: 700,
            effectiveViewport: new Avalonia.Rect(50, 0, 950, 550),
            out var bottomLeftClipped));
        Assert.Equal(60, bottomLeftClipped.ContainerTopLevelX);
        Assert.Equal(100, bottomLeftClipped.ContainerTopLevelY);
        Assert.Equal(950, bottomLeftClipped.ContainerWidth);
        Assert.Equal(550, bottomLeftClipped.ContainerHeight);
        Assert.Equal(-50, bottomLeftClipped.ChildOffsetX);
        Assert.Equal(-150, bottomLeftClipped.ChildOffsetY);

        // Completely clipped off-screen returns false.
        Assert.False(MacOSUnderlayHost.TryComputeUnderlayGeometry(
            originInTopLevelX: 0,
            originInTopLevelY: 0,
            fullWidth: 1000,
            fullHeight: 700,
            effectiveViewport: new Avalonia.Rect(0, 800, 1000, 200),
            out _));

        // Zero or non-finite dimensions return false.
        Assert.False(MacOSUnderlayHost.TryComputeUnderlayGeometry(0, 0, 0, 700, null, out _));
        Assert.False(MacOSUnderlayHost.TryComputeUnderlayGeometry(double.NaN, 0, 1000, 700, null, out _));
    }

    [Fact]
    public void NativeWebView_MacOSBackend_AcceptsValidCompositedFrameRateLimitAndPassthroughOverride()
    {
        using var backend = new MacOSNativeWebViewBackend();
        using var webView = new NativeWebView.Controls.NativeWebView(backend);

        webView.CompositedFrameRateLimit = 30;
        Assert.Equal(30, webView.CompositedFrameRateLimit);

        webView.CompositedFrameRateLimit = null;
        Assert.Null(webView.CompositedFrameRateLimit);

        webView.SetCompositedPassthroughOverride(true);
        Assert.True(webView.MacOsCompositedPassthroughOverride);

        webView.SetCompositedPassthroughOverride(null);
        Assert.Null(webView.MacOsCompositedPassthroughOverride);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(-60)]
    public void NativeWebView_CompositedFrameRateLimit_RejectsNonPositiveValues(int invalidLimit)
    {
        using var backend = new MacOSNativeWebViewBackend();
        using var webView = new NativeWebView.Controls.NativeWebView(backend);

        Assert.Throws<ArgumentException>(() => webView.CompositedFrameRateLimit = invalidLimit);
    }

    [Fact]
    public void MacOSCapturePacer_FrameRateLimitVsIdlePrecedence_AndObserveFrameChangedTiers()
    {
        var pacer = new MacOSCapturePacer();
        Assert.True(pacer.ObserveFrameChanged(changed: true));

        // Drive unchanged streak past MildIdleFrames (moderate idle floor = 66 ms).
        for (var i = 0; i <= MacOSCapturePacer.MildIdleFrames; i++)
            Assert.False(pacer.ObserveFrameChanged(changed: false));

        // 30 FPS (33.3 ms) < moderate idle floor (66 ms) -> idle floor wins.
        Assert.Equal(MacOSCapturePacer.ModerateIdleInterval, pacer.ComputeNextDelay(frameRateLimit: 30, TimeSpan.Zero));

        // 5 FPS (200 ms) > moderate idle floor (66 ms) -> explicit rate limit wins.
        Assert.Equal(TimeSpan.FromMilliseconds(200), pacer.ComputeNextDelay(frameRateLimit: 5, TimeSpan.Zero));

        // Drive past ModerateIdleFrames (deep idle floor = 100 ms).
        for (var i = pacer.UnchangedStreak; i <= MacOSCapturePacer.ModerateIdleFrames; i++)
            Assert.False(pacer.ObserveFrameChanged(changed: false));

        Assert.Equal(MacOSCapturePacer.DeepIdleInterval, pacer.ComputeNextDelay(frameRateLimit: 20, TimeSpan.Zero));
        Assert.Equal(TimeSpan.FromMilliseconds(250), pacer.ComputeNextDelay(frameRateLimit: 4, TimeSpan.Zero));
    }

    [Fact]
    public void MacOSRawSnapshot_HasPixelDifference_IgnoresPaddedStrideBytes_AndHandlesEdgeCases()
    {
        const int width = 32;
        const int height = 16;
        const int rowBytes = width * 4; // 128 bytes of active pixels
        const int stride = 192;         // 64 bytes of inter-row padding
        var prev = new byte[stride * height];
        var curr = new byte[stride * height];

        var prevHandle = GCHandle.Alloc(prev, GCHandleType.Pinned);
        var currHandle = GCHandle.Alloc(curr, GCHandleType.Pinned);
        try
        {
            var prevPtr = prevHandle.AddrOfPinnedObject();
            var currPtr = currHandle.AddrOfPinnedObject();
            var lastDiffOffset = 0;

            // Mutating ONLY inter-row padding bytes beyond width * 4 must NOT report a visual difference.
            for (var y = 0; y < height; y++)
            {
                curr[y * stride + rowBytes] = 0xAA;
                curr[y * stride + stride - 1] = 0x55;
            }

            Assert.False(MacOSRawSnapshot.HasPixelDifference(
                prevPtr, prev.Length, width, height, stride, true,
                currPtr, curr.Length, width, height, stride, true,
                ref lastDiffOffset));

            // Mutating the last active pixel on row 9 (x = width - 1) MUST report a difference.
            var activeByteOffset = 9 * stride + rowBytes - 1;
            curr[activeByteOffset] = 0x77;
            Assert.True(MacOSRawSnapshot.HasPixelDifference(
                prevPtr, prev.Length, width, height, stride, true,
                currPtr, curr.Length, width, height, stride, true,
                ref lastDiffOffset));
            Assert.Equal(activeByteOffset, lastDiffOffset);

            // Stale out-of-range hint offset is safely ignored without out-of-bounds access.
            var staleOffset = prev.Length * 4;
            Assert.True(MacOSRawSnapshot.HasPixelDifference(
                prevPtr, prev.Length, width, height, stride, true,
                currPtr, curr.Length, width, height, stride, true,
                ref staleOffset));
            Assert.Equal(activeByteOffset, staleOffset);

            // Identical pointers short-circuit cleanly to false.
            Assert.False(MacOSRawSnapshot.HasPixelDifference(
                prevPtr, prev.Length, width, height, stride, true,
                prevPtr, prev.Length, width, height, stride, true,
                ref lastDiffOffset));

            // Null pointer or truncated length safely returns true and resets offset.
            Assert.True(MacOSRawSnapshot.HasPixelDifference(
                0, prev.Length, width, height, stride, true,
                currPtr, curr.Length, width, height, stride, true,
                ref lastDiffOffset));
            Assert.Equal(0, lastDiffOffset);

            lastDiffOffset = 64;
            Assert.True(MacOSRawSnapshot.HasPixelDifference(
                prevPtr, stride * (height - 1), width, height, stride, true,
                currPtr, curr.Length, width, height, stride, true,
                ref lastDiffOffset));
            Assert.Equal(0, lastDiffOffset);
        }
        finally
        {
            prevHandle.Free();
            currHandle.Free();
        }
    }

    [Fact]
    public void MacOSMetalZeroCopyAlignment_RejectsZeroInvalidAndOverflowingInputs()
    {
        Assert.False(MacOSMetalGpuContext.TryComputeZeroCopyAlignment(0x1000_0000u, 65536, 0, 64, 256, 16384, 16, out _));
        Assert.False(MacOSMetalGpuContext.TryComputeZeroCopyAlignment(0x1000_0000u, 65536, 64, 0, 256, 16384, 16, out _));
        Assert.False(MacOSMetalGpuContext.TryComputeZeroCopyAlignment(0x1000_0000u, 65536, 64, 64, 256, 0, 16, out _));
        Assert.False(MacOSMetalGpuContext.TryComputeZeroCopyAlignment(0x1000_0000u, 65536, 64, 64, 256, 16384, 0, out _));
        Assert.False(MacOSMetalGpuContext.TryComputeZeroCopyAlignment(0u, 65536, 64, 64, 256, 16384, 16, out _));
        Assert.False(MacOSMetalGpuContext.TryComputeZeroCopyAlignment(0x1000_0000u, long.MaxValue, int.MaxValue, 1, 256, 16384, 16, out _));
    }

    [Fact]
    public void MacOSUnderlayHost_ComputeUnderlayGeometry_HandlesNegativeViewportAndFourSidedClipping()
    {
        // Viewport extending outside control bounds (negative origin + oversized) clamps to full control.
        Assert.True(MacOSUnderlayHost.TryComputeUnderlayGeometry(
            originInTopLevelX: 50,
            originInTopLevelY: 60,
            fullWidth: 400,
            fullHeight: 300,
            effectiveViewport: new Rect(-100, -50, 800, 600),
            out var clamped));
        Assert.Equal(50, clamped.ContainerTopLevelX);
        Assert.Equal(60, clamped.ContainerTopLevelY);
        Assert.Equal(400, clamped.ContainerWidth);
        Assert.Equal(300, clamped.ContainerHeight);
        Assert.Equal(0, clamped.ChildOffsetX);
        Assert.Equal(0, clamped.ChildOffsetY);

        // Simultaneous 4-sided clipping: left=30, top=40, right=50, bottom=60 on 400x300 control.
        Assert.True(MacOSUnderlayHost.TryComputeUnderlayGeometry(
            originInTopLevelX: 100,
            originInTopLevelY: 200,
            fullWidth: 400,
            fullHeight: 300,
            effectiveViewport: new Rect(30, 40, 320, 200),
            out var fourSided));
        Assert.Equal(130, fourSided.ContainerTopLevelX);
        Assert.Equal(240, fourSided.ContainerTopLevelY);
        Assert.Equal(320, fourSided.ContainerWidth);
        Assert.Equal(200, fourSided.ContainerHeight);
        Assert.Equal(-30, fourSided.ChildOffsetX);
        Assert.Equal(-60, fourSided.ChildOffsetY);
        Assert.Equal(400, fourSided.ChildWidth);
        Assert.Equal(300, fourSided.ChildHeight);
    }

    [Fact]
    public void MacOSCompositedPresenter_IsNonTranslationLinearTransform_ClassifiesMatricesAccurately()
    {
        Assert.False(MacOSCompositedPresenter.IsNonTranslationLinearTransform(Matrix.Identity));
        Assert.False(MacOSCompositedPresenter.IsNonTranslationLinearTransform(Matrix.CreateTranslation(125.5, -42.25)));

        Assert.True(MacOSCompositedPresenter.IsNonTranslationLinearTransform(Matrix.CreateRotation(0.25)));
        Assert.True(MacOSCompositedPresenter.IsNonTranslationLinearTransform(Matrix.CreateScale(1.5, 1.5)));
        Assert.True(MacOSCompositedPresenter.IsNonTranslationLinearTransform(Matrix.CreateScale(-1.0, 1.0)));
        Assert.True(MacOSCompositedPresenter.IsNonTranslationLinearTransform(Matrix.CreateSkew(0.1, 0.0)));
    }

    [Fact]
    public void MacOSCompositedPresenter_ComputeBlurredSnapshotWidthInPoints_AlignsAndClampsCorrectly()
    {
        // Standard 2x Retina 1000 pt -> 500 pt (1000 px, 4000 bytesPerRow -> 16-byte aligned).
        Assert.Equal(500d, MacOSCompositedPresenter.ComputeBlurredSnapshotWidthInPoints(1000d, 2d));

        // Odd 2x Retina 1001 pt -> ceil(500.5) = 501 -> aligned up to 504 pt (multiple of 4).
        Assert.Equal(504d, MacOSCompositedPresenter.ComputeBlurredSnapshotWidthInPoints(1001d, 2d));

        // Tiny control does not upscale beyond control width.
        Assert.Equal(3d, MacOSCompositedPresenter.ComputeBlurredSnapshotWidthInPoints(3d, 2d));

        // 1x display or invalid dimensions return 0 (use native width).
        Assert.Equal(0d, MacOSCompositedPresenter.ComputeBlurredSnapshotWidthInPoints(1000d, 1d));
        Assert.Equal(0d, MacOSCompositedPresenter.ComputeBlurredSnapshotWidthInPoints(0d, 2d));
        Assert.Equal(0d, MacOSCompositedPresenter.ComputeBlurredSnapshotWidthInPoints(double.NaN, 2d));
        Assert.Equal(0d, MacOSCompositedPresenter.ComputeBlurredSnapshotWidthInPoints(1000d, double.PositiveInfinity));
    }

    [Fact]
    public void MacOSUnderlayHost_ScrollGesturePhaseHelpers_ClassifyStartAndTerminalEvents()
    {
        const nuint began = 1u << 0;
        const nuint changed = 1u << 2;
        const nuint ended = 1u << 3;
        const nuint cancelled = 1u << 4;
        const nuint mayBegin = 1u << 5;

        // Fresh discrete wheel (phase=0, momentum=0) and trackpad begin/mayBegin start a gesture.
        Assert.True(MacOSUnderlayHost.IsScrollGestureStart(0, 0));
        Assert.True(MacOSUnderlayHost.IsScrollGestureStart(began, 0));
        Assert.True(MacOSUnderlayHost.IsScrollGestureStart(mayBegin, 0));
        Assert.False(MacOSUnderlayHost.IsScrollGestureStart(changed, 0));
        Assert.False(MacOSUnderlayHost.IsScrollGestureStart(0, began));
        Assert.False(MacOSUnderlayHost.IsScrollGestureStart(0, changed));

        // Finger lift (phase=ended, momentum=0) is NOT terminal because momentum may immediately follow.
        Assert.False(MacOSUnderlayHost.IsScrollGestureTerminal(ended, 0));
        Assert.False(MacOSUnderlayHost.IsScrollGestureTerminal(changed, 0));

        // Cancelled gesture or momentum end/cancel IS terminal.
        Assert.True(MacOSUnderlayHost.IsScrollGestureTerminal(cancelled, 0));
        Assert.True(MacOSUnderlayHost.IsScrollGestureTerminal(0, ended));
        Assert.True(MacOSUnderlayHost.IsScrollGestureTerminal(0, cancelled));
    }

    [Fact]
    public async Task CaptureRenderFrameAsync_CoalescesConcurrentCallersOntoSingleCapture()
    {
        using var backend = new ControlledFrameSourceBackend();
        using var webView = new NativeWebView.Controls.NativeWebView(backend)
        {
            RenderMode = NativeWebViewRenderMode.Offscreen,
        };

        // Mark composited presenter active so headless unit test skips WriteableBitmap allocation.
        var presenterField = typeof(NativeWebView.Controls.NativeWebView)
            .GetField("_compositedPresenter", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(presenterField);
        presenterField!.SetValue(webView, new FakeActiveCompositedPresenter());

        webView.Measure(new Size(320, 200));
        webView.Arrange(new Rect(0, 0, 320, 200));
        backend.ResetCaptureCount();

        var firstCaptureStarted = new TaskCompletionSource();
        var firstCaptureGate = new TaskCompletionSource<NativeWebViewRenderFrame?>();
        backend.ConfigureNextCapture((ct) =>
        {
            firstCaptureStarted.TrySetResult();
            return firstCaptureGate.Task.WaitAsync(ct);
        });

        var caller1Task = webView.CaptureRenderFrameAsync();
        Assert.True(firstCaptureStarted.Task.IsCompleted);
        var caller2Task = webView.CaptureRenderFrameAsync();

        var expectedFrame = CreateTestFrame(1);
        firstCaptureGate.SetResult(expectedFrame);

        var frame1 = await caller1Task.WaitAsync(TimeSpan.FromSeconds(15));
        var frame2 = await caller2Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Same(expectedFrame, frame1);
        Assert.Same(expectedFrame, frame2);
        Assert.Equal(1, backend.CaptureInvocationCount);
    }

    [Fact]
    public void CaptureRenderFrameAsync_CancellingFirstCaller_DoesNotFailSecondCoalescedCaller()
    {
        RunWithCurrentThreadSyncContext(async () =>
        {
            using var backend = new ControlledFrameSourceBackend();
            using var webView = new NativeWebView.Controls.NativeWebView(backend)
            {
                RenderMode = NativeWebViewRenderMode.Offscreen,
            };

            var presenterField = typeof(NativeWebView.Controls.NativeWebView)
                .GetField("_compositedPresenter", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(presenterField);
            presenterField!.SetValue(webView, new FakeActiveCompositedPresenter());

            webView.Measure(new Size(320, 200));
            webView.Arrange(new Rect(0, 0, 320, 200));
            backend.ResetCaptureCount();

            var firstCaptureStarted = new TaskCompletionSource();
            var firstCaptureTcs = new TaskCompletionSource<NativeWebViewRenderFrame?>();
            var fallbackFrame = CreateTestFrame(2);
            var callIndex = 0;
            backend.ConfigureNextCapture((ct) =>
            {
                if (Interlocked.Increment(ref callIndex) == 1)
                {
                    firstCaptureStarted.TrySetResult();
                    var registration = ct.Register(() => firstCaptureTcs.TrySetCanceled(ct));
                    firstCaptureTcs.Task.ContinueWith(
                        static (_, state) => ((CancellationTokenRegistration)state!).Dispose(),
                        registration,
                        CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                    return firstCaptureTcs.Task;
                }

                return Task.FromResult<NativeWebViewRenderFrame?>(fallbackFrame);
            });

            using var caller1Cts = new CancellationTokenSource();
            var cancelledCaller1Task = webView.CaptureRenderFrameAsync(caller1Cts.Token);
            Assert.True(firstCaptureStarted.Task.IsCompleted);
            var resilientCaller2Task = webView.CaptureRenderFrameAsync();

            caller1Cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledCaller1Task.WaitAsync(TimeSpan.FromSeconds(15)));
            var recoveredFrame = await resilientCaller2Task.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Same(fallbackFrame, recoveredFrame);
            Assert.Equal(2, backend.CaptureInvocationCount);
        });
    }

    private static void RunWithCurrentThreadSyncContext(Func<Task> action)
    {
        var previous = SynchronizationContext.Current;
        using var context = new SingleThreadSynchronizationContext();
        SynchronizationContext.SetSynchronizationContext(context);
        try
        {
            var task = action();
            task.ContinueWith(
                _ => context.Complete(),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            context.RunLoop();
            task.GetAwaiter().GetResult();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    private sealed class SingleThreadSynchronizationContext : SynchronizationContext, IDisposable
    {
        private readonly System.Collections.Concurrent.BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = [];

        public override void Post(SendOrPostCallback d, object? state)
        {
            try
            {
                _queue.Add((d, state));
            }
            catch (InvalidOperationException)
            {
            }
        }

        public void Complete() => _queue.CompleteAdding();

        public void RunLoop()
        {
            foreach (var (callback, state) in _queue.GetConsumingEnumerable())
                callback(state);
        }

        public void Dispose() => _queue.Dispose();
    }

    private static NativeWebViewRenderFrame CreateTestFrame(long frameId) =>
        new(
            pixelWidth: 4,
            pixelHeight: 2,
            bytesPerRow: 16,
            pixelFormat: NativeWebViewRenderPixelFormat.Bgra8888Premultiplied,
            pixelData: new byte[32],
            isSynthetic: false,
            frameId: frameId,
            capturedAtUtc: DateTimeOffset.UtcNow,
            renderMode: NativeWebViewRenderMode.Offscreen,
            origin: NativeWebViewRenderFrameOrigin.NativeCapture);

    private sealed class FakeActiveCompositedPresenter : INativeWebViewCompositedPresenter
    {
        public bool IsSupported => true;
        public bool IsComposited => true;
        public void Update() { }
        public void Dispose() { }
    }

    private sealed class ControlledFrameSourceBackend : NativeWebViewBackendStubBase
    {
        private Func<CancellationToken, Task<NativeWebViewRenderFrame?>>? _handler;
        private int _captureCount;

        public ControlledFrameSourceBackend()
            : base(
                NativeWebViewPlatform.MacOS,
                new WebViewPlatformFeatures(
                    NativeWebViewPlatform.MacOS,
                    NativeWebViewFeature.EmbeddedView |
                    NativeWebViewFeature.GpuSurfaceRendering |
                    NativeWebViewFeature.OffscreenRendering |
                    NativeWebViewFeature.RenderFrameCapture))
        {
        }

        public int CaptureInvocationCount => Volatile.Read(ref _captureCount);

        public void ResetCaptureCount() => Interlocked.Exchange(ref _captureCount, 0);

        public void ConfigureNextCapture(Func<CancellationToken, Task<NativeWebViewRenderFrame?>> handler) =>
            _handler = handler;

        public override bool SupportsRenderMode(NativeWebViewRenderMode renderMode) =>
            renderMode == NativeWebViewRenderMode.Offscreen;

        public override Task<NativeWebViewRenderFrame?> CaptureFrameAsync(
            NativeWebViewRenderMode renderMode,
            NativeWebViewRenderFrameRequest request,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _captureCount);
            return _handler is not null
                ? _handler(cancellationToken)
                : Task.FromResult<NativeWebViewRenderFrame?>(null);
        }
    }
}
