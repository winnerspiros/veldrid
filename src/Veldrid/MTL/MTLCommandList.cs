using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using Veldrid.MetalBindings;

namespace Veldrid.MTL
{
    internal unsafe class MtlCommandList : CommandList
    {
        public MTLCommandBuffer CommandBuffer => cb;

        public override bool IsDisposed => disposed;

        public override string Name { get; set; }
        private readonly MtlGraphicsDevice gd;

        private readonly List<MtlBuffer> availableStagingBuffers = new List<MtlBuffer>();
        private readonly CommandBufferUsageList<MtlBuffer> submittedStagingBuffers = new CommandBufferUsageList<MtlBuffer>();
        private readonly Lock submittedCommandsLock = new Lock();
        private readonly CommandBufferUsageList<MtlFence> completionFences = new CommandBufferUsageList<MtlFence>();

        // ── Binding state cache: arrays indexed by slot for O(1) lookup ──────────
        // Metal maximum: 31 buffer slots, 128 texture/sampler slots per stage.
        // Practical Veldrid maximum is much lower; 64 covers all realistic cases.
        private const int MaxBoundBufferSlots = 64;
        private const int MaxBoundTextureSlots = 64;
        private const int MaxBoundSamplerSlots = 64;

        // Buffers: track the DeviceBufferRange bound at each slot per stage.
        // A generation counter invalidates all slots on encoder reset (O(1) clear).
        private uint bufferBindGeneration;
        private readonly DeviceBufferRange[] boundVertexBufferSlots = new DeviceBufferRange[MaxBoundBufferSlots];
        private readonly uint[] boundVertexBufferGen = new uint[MaxBoundBufferSlots];
        private readonly DeviceBufferRange[] boundFragmentBufferSlots = new DeviceBufferRange[MaxBoundBufferSlots];
        private readonly uint[] boundFragmentBufferGen = new uint[MaxBoundBufferSlots];
        private readonly DeviceBufferRange[] boundComputeBufferSlots = new DeviceBufferRange[MaxBoundBufferSlots];
        private readonly uint[] boundComputeBufferGen = new uint[MaxBoundBufferSlots];

        // Textures: track native pointer at each slot per stage.
        private uint textureBindGeneration;
        private readonly IntPtr[] boundVertexTextureSlots = new IntPtr[MaxBoundTextureSlots];
        private readonly uint[] boundVertexTextureGen = new uint[MaxBoundTextureSlots];
        private readonly IntPtr[] boundFragmentTextureSlots = new IntPtr[MaxBoundTextureSlots];
        private readonly uint[] boundFragmentTextureGen = new uint[MaxBoundTextureSlots];
        private readonly IntPtr[] boundComputeTextureSlots = new IntPtr[MaxBoundTextureSlots];
        private readonly uint[] boundComputeTextureGen = new uint[MaxBoundTextureSlots];

        // Samplers: track native pointer at each slot per stage.
        private uint samplerBindGeneration;
        private readonly IntPtr[] boundVertexSamplerSlots = new IntPtr[MaxBoundSamplerSlots];
        private readonly uint[] boundVertexSamplerGen = new uint[MaxBoundSamplerSlots];
        private readonly IntPtr[] boundFragmentSamplerSlots = new IntPtr[MaxBoundSamplerSlots];
        private readonly uint[] boundFragmentSamplerGen = new uint[MaxBoundSamplerSlots];
        private readonly IntPtr[] boundComputeSamplerSlots = new IntPtr[MaxBoundSamplerSlots];
        private readonly uint[] boundComputeSamplerGen = new uint[MaxBoundSamplerSlots];

        private bool renderEncoderActive => !rce.IsNull;
        private bool blitEncoderActive => !bce.IsNull;
        private bool computeEncoderActive => !cce.IsNull;
        private MTLCommandBuffer cb;
        private MtlFramebuffer mtlFramebuffer;
        private uint viewportCount;
        private bool currentFramebufferEverActive;
        private MTLRenderCommandEncoder rce;
        private MTLBlitCommandEncoder bce;
        private MTLComputeCommandEncoder cce;
        private RgbaFloat?[] clearColors = Array.Empty<RgbaFloat?>();
        private (float depth, byte stencil)? clearDepth;
        private MtlBuffer indexBuffer;
        private uint ibOffset;
        private MTLIndexType indexType;
        private MtlPipeline lastGraphicsPipeline;
        private MtlPipeline graphicsPipeline;
        private MtlPipeline lastComputePipeline;
        private MtlPipeline computePipeline;
        private MTLViewport[] viewports = Array.Empty<MTLViewport>();
        private bool viewportsChanged;
        private MTLScissorRect[] activeScissorRects = Array.Empty<MTLScissorRect>();
        private MTLScissorRect[] scissorRects = Array.Empty<MTLScissorRect>();
        private uint graphicsResourceSetCount;
        private BoundResourceSetInfo[] graphicsResourceSets;
        private bool[] graphicsResourceSetsActive;
        private uint computeResourceSetCount;
        private BoundResourceSetInfo[] computeResourceSets;
        private bool[] computeResourceSetsActive;
        private uint vertexBufferCount;
        private uint nonVertexBufferCount;
        private MtlBuffer[] vertexBuffers;
        private bool[] vertexBuffersActive;
        private uint[] vbOffsets;
        private bool[] vbOffsetsActive;
        private bool disposed;

        public MtlCommandList(ref CommandListDescription description, MtlGraphicsDevice gd)
            : base(ref description, gd.Features, gd.UniformBufferMinOffsetAlignment, gd.StructuredBufferMinOffsetAlignment)
        {
            this.gd = gd;
        }

        #region Disposal

        public override void Dispose()
        {
            if (!disposed)
            {
                disposed = true;
                ensureNoRenderPass();

                lock (submittedStagingBuffers)
                {
                    foreach (var buffer in availableStagingBuffers)
                        buffer.Dispose();

                    foreach (var buffer in submittedStagingBuffers.EnumerateItems())
                        buffer.Dispose();

                    submittedStagingBuffers.Clear();
                }

                if (cb.NativePtr != IntPtr.Zero) ObjectiveCRuntime.release(cb.NativePtr);
            }
        }

        #endregion

        public MTLCommandBuffer Commit()
        {
            cb.commit();
            var ret = cb;
            cb = default;
            return ret;
        }

        public override void Begin()
        {
            if (cb.NativePtr != IntPtr.Zero) ObjectiveCRuntime.release(cb.NativePtr);

            using (NSAutoreleasePool.Begin())
            {
                cb = gd.CommandQueue.commandBuffer();
                ObjectiveCRuntime.retain(cb.NativePtr);
            }

            ClearCachedState();
        }

        public override void Dispatch(uint groupCountX, uint groupCountY, uint groupCountZ)
        {
            preComputeCommand();
            cce.dispatchThreadGroups(
                new MTLSize(groupCountX, groupCountY, groupCountZ),
                computePipeline.ThreadsPerThreadgroup);
        }

        public override void End()
        {
            ensureNoBlitEncoder();
            ensureNoComputeEncoder();

            if (!currentFramebufferEverActive && mtlFramebuffer != null) beginCurrentRenderPass();
            ensureNoRenderPass();
        }

        public override void SetScissorRect(uint index, uint x, uint y, uint width, uint height)
        {
            scissorRects[index] = new MTLScissorRect(x, y, width, height);
        }

        public override void SetViewport(uint index, ref Viewport viewport)
        {
            ref var current = ref viewports[index];
            if (current.originX != viewport.X
                || current.originY != viewport.Y
                || current.width != viewport.Width
                || current.height != viewport.Height
                || current.znear != viewport.MinDepth
                || current.zfar != viewport.MaxDepth)
            {
                current = new MTLViewport(
                    viewport.X,
                    viewport.Y,
                    viewport.Width,
                    viewport.Height,
                    viewport.MinDepth,
                    viewport.MaxDepth);
                viewportsChanged = true;
            }
        }

        public void SetCompletionFence(MTLCommandBuffer cb, MtlFence fence)
        {
            lock (submittedCommandsLock)
            {
                Debug.Assert(!completionFences.Contains(cb));
                completionFences.Add(cb, fence);
            }
        }

        public void OnCompleted(MTLCommandBuffer cb)
        {
            lock (submittedCommandsLock)
            {
                foreach (var fence in completionFences.EnumerateAndRemove(cb))
                    fence.Set();

                foreach (var buffer in submittedStagingBuffers.EnumerateAndRemove(cb))
                    availableStagingBuffers.Add(buffer);
            }
        }

        protected override void CopyBufferCore(
            DeviceBuffer source,
            uint sourceOffset,
            DeviceBuffer destination,
            uint destinationOffset,
            uint sizeInBytes)
        {
            var mtlSrc = Util.AssertSubtype<DeviceBuffer, MtlBuffer>(source);
            var mtlDst = Util.AssertSubtype<DeviceBuffer, MtlBuffer>(destination);

            if (sourceOffset % 4 != 0 || destinationOffset % 4 != 0 || sizeInBytes % 4 != 0)
            {
                // Unaligned copy -- use special compute shader.
                ensureComputeEncoder();
                cce.setComputePipelineState(gd.GetUnalignedBufferCopyPipeline());
                cce.setBuffer(mtlSrc.DeviceBuffer, UIntPtr.Zero, 0);
                cce.setBuffer(mtlDst.DeviceBuffer, UIntPtr.Zero, 1);

                MtlUnalignedBufferCopyInfo copyInfo;
                copyInfo.SourceOffset = sourceOffset;
                copyInfo.DestinationOffset = destinationOffset;
                copyInfo.CopySize = sizeInBytes;

                cce.setBytes(&copyInfo, (UIntPtr)sizeof(MtlUnalignedBufferCopyInfo), 2);
                cce.dispatchThreadGroups(new MTLSize(1, 1, 1), new MTLSize(1, 1, 1));
            }
            else
            {
                ensureBlitEncoder();
                bce.copy(
                    mtlSrc.DeviceBuffer, sourceOffset,
                    mtlDst.DeviceBuffer, destinationOffset,
                    sizeInBytes);
            }
        }

        protected override void CopyTextureCore(
            Texture source, uint srcX, uint srcY, uint srcZ, uint srcMipLevel, uint srcBaseArrayLayer,
            Texture destination, uint dstX, uint dstY, uint dstZ, uint dstMipLevel, uint dstBaseArrayLayer,
            uint width, uint height, uint depth, uint layerCount)
        {
            ensureBlitEncoder();
            var srcMtlTexture = Util.AssertSubtype<Texture, MtlTexture>(source);
            var dstMtlTexture = Util.AssertSubtype<Texture, MtlTexture>(destination);

            bool srcIsStaging = (source.Usage & TextureUsage.Staging) != 0;
            bool dstIsStaging = (destination.Usage & TextureUsage.Staging) != 0;

            if (srcIsStaging && !dstIsStaging)
            {
                // Staging -> Normal
                var srcBuffer = srcMtlTexture.StagingBuffer;
                var dstTexture = dstMtlTexture.DeviceTexture;

                Util.GetMipDimensions(srcMtlTexture, srcMipLevel, out uint mipWidth, out uint mipHeight, out uint _);

                for (uint layer = 0; layer < layerCount; layer++)
                {
                    uint blockSize = FormatHelpers.IsCompressedFormat(srcMtlTexture.Format) ? 4u : 1u;
                    uint compressedSrcX = srcX / blockSize;
                    uint compressedSrcY = srcY / blockSize;
                    uint blockSizeInBytes = blockSize == 1
                        ? FormatSizeHelpers.GetSizeInBytes(srcMtlTexture.Format)
                        : FormatHelpers.GetBlockSizeInBytes(srcMtlTexture.Format);

                    ulong srcSubresourceBase = Util.ComputeSubresourceOffset(
                        srcMtlTexture,
                        srcMipLevel,
                        layer + srcBaseArrayLayer);
                    srcMtlTexture.GetSubresourceLayout(
                        srcMipLevel,
                        srcBaseArrayLayer + layer,
                        out uint srcRowPitch,
                        out uint srcDepthPitch);
                    ulong sourceOffset = srcSubresourceBase
                                         + srcDepthPitch * srcZ
                                         + srcRowPitch * compressedSrcY
                                         + blockSizeInBytes * compressedSrcX;

                    uint copyWidth = width > mipWidth && width <= blockSize
                        ? mipWidth
                        : width;

                    uint copyHeight = height > mipHeight && height <= blockSize
                        ? mipHeight
                        : height;

                    var sourceSize = new MTLSize(copyWidth, copyHeight, depth);
                    if (dstMtlTexture.Type != TextureType.Texture3D) srcDepthPitch = 0;
                    bce.copyFromBuffer(
                        srcBuffer,
                        (UIntPtr)sourceOffset,
                        srcRowPitch,
                        srcDepthPitch,
                        sourceSize,
                        dstTexture,
                        dstBaseArrayLayer + layer,
                        dstMipLevel,
                        new MTLOrigin(dstX, dstY, dstZ),
                        gd.MetalFeatures.IsMacOS);
                }
            }
            else if (srcIsStaging)
            {
                for (uint layer = 0; layer < layerCount; layer++)
                {
                    // Staging -> Staging
                    ulong srcSubresourceBase = Util.ComputeSubresourceOffset(
                        srcMtlTexture,
                        srcMipLevel,
                        layer + srcBaseArrayLayer);
                    srcMtlTexture.GetSubresourceLayout(
                        srcMipLevel,
                        srcBaseArrayLayer + layer,
                        out uint srcRowPitch,
                        out uint srcDepthPitch);

                    ulong dstSubresourceBase = Util.ComputeSubresourceOffset(
                        dstMtlTexture,
                        dstMipLevel,
                        layer + dstBaseArrayLayer);
                    dstMtlTexture.GetSubresourceLayout(
                        dstMipLevel,
                        dstBaseArrayLayer + layer,
                        out uint dstRowPitch,
                        out uint dstDepthPitch);

                    uint blockSize = FormatHelpers.IsCompressedFormat(dstMtlTexture.Format) ? 4u : 1u;

                    if (blockSize == 1)
                    {
                        uint pixelSize = FormatSizeHelpers.GetSizeInBytes(dstMtlTexture.Format);
                        uint copySize = width * pixelSize;

                        for (uint zz = 0; zz < depth; zz++)
                        {
                            for (uint yy = 0; yy < height; yy++)
                            {
                                ulong srcRowOffset = srcSubresourceBase
                                                     + srcDepthPitch * (zz + srcZ)
                                                     + srcRowPitch * (yy + srcY)
                                                     + pixelSize * srcX;
                                ulong dstRowOffset = dstSubresourceBase
                                                     + dstDepthPitch * (zz + dstZ)
                                                     + dstRowPitch * (yy + dstY)
                                                     + pixelSize * dstX;
                                bce.copy(
                                    srcMtlTexture.StagingBuffer,
                                    (UIntPtr)srcRowOffset,
                                    dstMtlTexture.StagingBuffer,
                                    (UIntPtr)dstRowOffset,
                                    copySize);
                            }
                        }
                    }
                    else // blockSize != 1
                    {
                        uint paddedWidth = Math.Max(blockSize, width);
                        uint paddedHeight = Math.Max(blockSize, height);
                        uint numRows = FormatHelpers.GetNumRows(paddedHeight, srcMtlTexture.Format);
                        uint rowPitch = FormatHelpers.GetRowPitch(paddedWidth, srcMtlTexture.Format);

                        uint compressedSrcX = srcX / 4;
                        uint compressedSrcY = srcY / 4;
                        uint compressedDstX = dstX / 4;
                        uint compressedDstY = dstY / 4;
                        uint blockSizeInBytes = FormatHelpers.GetBlockSizeInBytes(srcMtlTexture.Format);

                        for (uint zz = 0; zz < depth; zz++)
                        {
                            for (uint row = 0; row < numRows; row++)
                            {
                                ulong srcRowOffset = srcSubresourceBase
                                                     + srcDepthPitch * (zz + srcZ)
                                                     + srcRowPitch * (row + compressedSrcY)
                                                     + blockSizeInBytes * compressedSrcX;
                                ulong dstRowOffset = dstSubresourceBase
                                                     + dstDepthPitch * (zz + dstZ)
                                                     + dstRowPitch * (row + compressedDstY)
                                                     + blockSizeInBytes * compressedDstX;
                                bce.copy(
                                    srcMtlTexture.StagingBuffer,
                                    (UIntPtr)srcRowOffset,
                                    dstMtlTexture.StagingBuffer,
                                    (UIntPtr)dstRowOffset,
                                    rowPitch);
                            }
                        }
                    }
                }
            }
            else if (dstIsStaging)
            {
                // Normal -> Staging
                var srcOrigin = new MTLOrigin(srcX, srcY, srcZ);
                var srcSize = new MTLSize(width, height, depth);

                for (uint layer = 0; layer < layerCount; layer++)
                {
                    dstMtlTexture.GetSubresourceLayout(
                        dstMipLevel,
                        dstBaseArrayLayer + layer,
                        out uint dstBytesPerRow,
                        out uint dstBytesPerImage);

                    Util.GetMipDimensions(srcMtlTexture, dstMipLevel, out uint mipWidth, out uint mipHeight, out uint _);
                    uint blockSize = FormatHelpers.IsCompressedFormat(srcMtlTexture.Format) ? 4u : 1u;
                    uint bufferRowLength = Math.Max(mipWidth, blockSize);
                    uint bufferImageHeight = Math.Max(mipHeight, blockSize);
                    uint compressedDstX = dstX / blockSize;
                    uint compressedDstY = dstY / blockSize;
                    uint blockSizeInBytes = blockSize == 1
                        ? FormatSizeHelpers.GetSizeInBytes(srcMtlTexture.Format)
                        : FormatHelpers.GetBlockSizeInBytes(srcMtlTexture.Format);
                    uint rowPitch = FormatHelpers.GetRowPitch(bufferRowLength, srcMtlTexture.Format);
                    uint depthPitch = FormatHelpers.GetDepthPitch(rowPitch, bufferImageHeight, srcMtlTexture.Format);

                    ulong dstOffset = Util.ComputeSubresourceOffset(dstMtlTexture, dstMipLevel, dstBaseArrayLayer + layer)
                                      + dstZ * depthPitch
                                      + compressedDstY * rowPitch
                                      + compressedDstX * blockSizeInBytes;

                    bce.copyTextureToBuffer(
                        srcMtlTexture.DeviceTexture,
                        srcBaseArrayLayer + layer,
                        srcMipLevel,
                        srcOrigin,
                        srcSize,
                        dstMtlTexture.StagingBuffer,
                        (UIntPtr)dstOffset,
                        dstBytesPerRow,
                        dstBytesPerImage);
                }
            }
            else
            {
                // Normal -> Normal
                for (uint layer = 0; layer < layerCount; layer++)
                {
                    bce.copyFromTexture(
                        srcMtlTexture.DeviceTexture,
                        srcBaseArrayLayer + layer,
                        srcMipLevel,
                        new MTLOrigin(srcX, srcY, srcZ),
                        new MTLSize(width, height, depth),
                        dstMtlTexture.DeviceTexture,
                        dstBaseArrayLayer + layer,
                        dstMipLevel,
                        new MTLOrigin(dstX, dstY, dstZ),
                        gd.MetalFeatures.IsMacOS);
                }
            }
        }

        protected override void DispatchIndirectCore(DeviceBuffer indirectBuffer, uint offset)
        {
            var mtlBuffer = Util.AssertSubtype<DeviceBuffer, MtlBuffer>(indirectBuffer);
            preComputeCommand();
            cce.dispatchThreadgroupsWithIndirectBuffer(
                mtlBuffer.DeviceBuffer,
                offset,
                computePipeline.ThreadsPerThreadgroup);
        }

        protected override void DrawIndexedIndirectCore(DeviceBuffer indirectBuffer, uint offset, uint drawCount, uint stride)
        {
            if (preDrawCommand())
            {
                var mtlBuffer = Util.AssertSubtype<DeviceBuffer, MtlBuffer>(indirectBuffer);

                for (uint i = 0; i < drawCount; i++)
                {
                    uint currentOffset = i * stride + offset;
                    rce.drawIndexedPrimitives(
                        graphicsPipeline.PrimitiveType,
                        indexType,
                        indexBuffer.DeviceBuffer,
                        ibOffset,
                        mtlBuffer.DeviceBuffer,
                        currentOffset);
                }
            }
        }

        protected override void DrawIndirectCore(DeviceBuffer indirectBuffer, uint offset, uint drawCount, uint stride)
        {
            if (preDrawCommand())
            {
                var mtlBuffer = Util.AssertSubtype<DeviceBuffer, MtlBuffer>(indirectBuffer);

                for (uint i = 0; i < drawCount; i++)
                {
                    uint currentOffset = i * stride + offset;
                    rce.drawPrimitives(graphicsPipeline.PrimitiveType, mtlBuffer.DeviceBuffer, currentOffset);
                }
            }
        }

        protected override void ResolveTextureCore(Texture source, Texture destination)
        {
            // MTLStoreActionStoreAndMultisampleResolve both stores the MSAA tile data back to the
            // source texture AND writes the resolved (single-sample) result to resolveTexture.
            // Using MultisampleResolve alone would leave the source texture contents undefined after
            // the render pass, which would corrupt any subsequent reads of the MSAA buffer (e.g. a
            // second resolve pass, or a pipeline that samples the MSAA surface directly).
            ensureNoBlitEncoder();
            ensureNoRenderPass();

            var mtlSrc = Util.AssertSubtype<Texture, MtlTexture>(source);
            var mtlDst = Util.AssertSubtype<Texture, MtlTexture>(destination);

            var rpDesc = MTLRenderPassDescriptor.New();
            var colorAttachment = rpDesc.colorAttachments[0];
            colorAttachment.texture = mtlSrc.DeviceTexture;
            colorAttachment.loadAction = MTLLoadAction.Load;
            colorAttachment.storeAction = MTLStoreAction.StoreAndMultisampleResolve;
            colorAttachment.resolveTexture = mtlDst.DeviceTexture;

            using (NSAutoreleasePool.Begin())
            {
                var encoder = cb.renderCommandEncoderWithDescriptor(rpDesc);
                encoder.endEncoding();
            }

            ObjectiveCRuntime.release(rpDesc.NativePtr);
        }

        protected override void SetComputeResourceSetCore(uint slot, ResourceSet set, uint dynamicOffsetCount, ref uint dynamicOffsets)
        {
            if (!computeResourceSets[slot].Equals(set, dynamicOffsetCount, ref dynamicOffsets))
            {
                computeResourceSets[slot].Offsets.Dispose();
                computeResourceSets[slot] = new BoundResourceSetInfo(set, dynamicOffsetCount, ref dynamicOffsets);
                computeResourceSetsActive[slot] = false;
            }
        }

        protected override void SetFramebufferCore(Framebuffer fb)
        {
            var newFb = Util.AssertSubtype<Framebuffer, MtlFramebuffer>(fb);

            // Same-framebuffer redundancy fast path. If the caller re-binds the framebuffer that's already
            // active and at least one draw has happened against it (so its render encoder is open), we
            // preserve the encoder. On Apple Silicon TBDR GPUs every render-encoder boundary is a tile
            // flush — keeping the encoder alive across redundant SetFramebuffer calls (which Veldrid
            // callers often issue defensively per draw node) avoids that bandwidth hit.
            //
            // We deliberately do NOT short-circuit when currentFramebufferEverActive == false, because the
            // logic below relies on the fb-change path to apply pending clear values via begin/endRenderPass.
            if (ReferenceEquals(mtlFramebuffer, newFb) && currentFramebufferEverActive) return;

            if (!currentFramebufferEverActive && mtlFramebuffer != null)
            {
                // This ensures that any submitted clear values will be used even if nothing has been drawn.
                if (ensureRenderPass()) endCurrentRenderPass();
            }

            ensureNoRenderPass();
            mtlFramebuffer = newFb;
            viewportCount = Math.Max(1u, (uint)fb.ColorTargets.Count);
            Util.EnsureArrayMinimumSize(ref viewports, viewportCount);
            Util.ClearArray(viewports);
            Util.EnsureArrayMinimumSize(ref scissorRects, viewportCount);
            Util.ClearArray(scissorRects);
            Util.EnsureArrayMinimumSize(ref activeScissorRects, viewportCount);
            Util.ClearArray(activeScissorRects);
            Util.EnsureArrayMinimumSize(ref clearColors, (uint)fb.ColorTargets.Count);
            Util.ClearArray(clearColors);
            currentFramebufferEverActive = false;
        }

        protected override void SetGraphicsResourceSetCore(uint slot, ResourceSet rs, uint dynamicOffsetCount, ref uint dynamicOffsets)
        {
            if (!graphicsResourceSets[slot].Equals(rs, dynamicOffsetCount, ref dynamicOffsets))
            {
                graphicsResourceSets[slot].Offsets.Dispose();
                graphicsResourceSets[slot] = new BoundResourceSetInfo(rs, dynamicOffsetCount, ref dynamicOffsets);
                graphicsResourceSetsActive[slot] = false;
            }
        }

        private bool preDrawCommand()
        {
            if (ensureRenderPass())
            {
                if (viewportsChanged)
                {
                    flushViewports();
                    viewportsChanged = false;
                }

                if (graphicsPipeline.ScissorTestEnabled)
                    flushScissorRects();

                Debug.Assert(graphicsPipeline != null);

                if (graphicsPipeline.RenderPipelineState.NativePtr != lastGraphicsPipeline?.RenderPipelineState.NativePtr)
                    rce.setRenderPipelineState(graphicsPipeline.RenderPipelineState);

                if (graphicsPipeline.CullMode != lastGraphicsPipeline?.CullMode)
                    rce.setCullMode(graphicsPipeline.CullMode);

                if (graphicsPipeline.FrontFace != lastGraphicsPipeline?.FrontFace)
                    rce.setFrontFacing(graphicsPipeline.FrontFace);

                if (graphicsPipeline.FillMode != lastGraphicsPipeline?.FillMode)
                    rce.setTriangleFillMode(graphicsPipeline.FillMode);

                var blendColor = graphicsPipeline.BlendColor;
                if (blendColor != lastGraphicsPipeline?.BlendColor)
                    rce.setBlendColor(blendColor.R, blendColor.G, blendColor.B, blendColor.A);

                if (Framebuffer.DepthTarget != null)
                {
                    if (graphicsPipeline.DepthStencilState.NativePtr != lastGraphicsPipeline?.DepthStencilState.NativePtr)
                        rce.setDepthStencilState(graphicsPipeline.DepthStencilState);

                    if (graphicsPipeline.DepthClipMode != lastGraphicsPipeline?.DepthClipMode)
                        rce.setDepthClipMode(graphicsPipeline.DepthClipMode);

                    if (graphicsPipeline.StencilReference != lastGraphicsPipeline?.StencilReference)
                        rce.setStencilReferenceValue(graphicsPipeline.StencilReference);
                }

                lastGraphicsPipeline = graphicsPipeline;

                for (uint i = 0; i < graphicsResourceSetCount; i++)
                {
                    if (!graphicsResourceSetsActive[i])
                    {
                        activateGraphicsResourceSet(i, graphicsResourceSets[i]);
                        graphicsResourceSetsActive[i] = true;
                    }
                }

                for (uint i = 0; i < vertexBufferCount; i++)
                {
                    UIntPtr index = graphicsPipeline.ResourceBindingModel == ResourceBindingModel.Improved
                        ? nonVertexBufferCount + i
                        : i;

                    if (!vertexBuffersActive[i])
                    {
                        rce.setVertexBuffer(
                            vertexBuffers[i].DeviceBuffer,
                            vbOffsets[i],
                            index);

                        vertexBuffersActive[i] = true;
                        vbOffsetsActive[i] = true;
                    }
                    else if (!vbOffsetsActive[i])
                    {
                        rce.setVertexBufferOffset(
                            vbOffsets[i],
                            index);

                        vbOffsetsActive[i] = true;
                    }
                }

                return true;
            }

            return false;
        }

        private void flushViewports()
        {
            if (gd.MetalFeatures.IsSupported(MTLFeatureSet.macOS_GPUFamily1_v3))
            {
                fixed (MTLViewport* viewportsPtr = &viewports[0])
                    rce.setViewports(viewportsPtr, viewportCount);
            }
            else
                rce.setViewport(viewports[0]);
        }

        private void flushScissorRects()
        {
            if (gd.MetalFeatures.IsSupported(MTLFeatureSet.macOS_GPUFamily1_v3))
            {
                bool scissorRectsChanged = false;

                for (int i = 0; i < scissorRects.Length; i++)
                {
                    scissorRectsChanged |= !scissorRects[i].Equals(activeScissorRects[i]);
                    activeScissorRects[i] = scissorRects[i];
                }

                if (scissorRectsChanged)
                {
                    fixed (MTLScissorRect* scissorRectsPtr = scissorRects)
                        rce.setScissorRects(scissorRectsPtr, viewportCount);
                }
            }
            else
            {
                if (!scissorRects[0].Equals(activeScissorRects[0]))
                    rce.setScissorRect(scissorRects[0]);

                activeScissorRects[0] = scissorRects[0];
            }
        }

        private void preComputeCommand()
        {
            ensureComputeEncoder();

            if (computePipeline.ComputePipelineState.NativePtr != lastComputePipeline?.ComputePipelineState.NativePtr)
                cce.setComputePipelineState(computePipeline.ComputePipelineState);

            lastComputePipeline = computePipeline;

            for (uint i = 0; i < computeResourceSetCount; i++)
            {
                if (!computeResourceSetsActive[i])
                {
                    activateComputeResourceSet(i, computeResourceSets[i]);
                    computeResourceSetsActive[i] = true;
                }
            }
        }

        private MtlBuffer getFreeStagingBuffer(uint sizeInBytes)
        {
            // Round small allocations up to a 64 KiB floor (mirroring the Vulkan staging-pool default)
            // so per-frame upload patterns that hit dozens of small UpdateBuffer / UpdateTexture calls reuse
            // the same pooled buffer instead of churning the Metal allocator. Allocations bigger than the
            // floor are left alone; capping recycle at a ceiling matches the VkGraphicsDevice 4 MiB rule.
            const uint min_pooled_staging_buffer_size = 64 * 1024;
            const uint max_pooled_staging_buffer_size = 4 * 1024 * 1024;

            uint allocSize = sizeInBytes < min_pooled_staging_buffer_size
                ? min_pooled_staging_buffer_size
                : sizeInBytes;

            lock (submittedCommandsLock)
            {
                for (int i = 0; i < availableStagingBuffers.Count; i++)
                {
                    var buffer = availableStagingBuffers[i];

                    if (buffer.SizeInBytes >= sizeInBytes)
                    {
                        // Swap-remove: O(1) instead of O(n) List.Remove.
                        int last = availableStagingBuffers.Count - 1;
                        availableStagingBuffers[i] = availableStagingBuffers[last];
                        availableStagingBuffers.RemoveAt(last);
                        return buffer;
                    }
                }
            }

            // Don't over-allocate giants: anything bigger than the recycle ceiling stays at exact size,
            // since it'd just be disposed on completion rather than returned to the pool.
            if (allocSize > max_pooled_staging_buffer_size && sizeInBytes >= max_pooled_staging_buffer_size)
                allocSize = sizeInBytes;

            var staging = gd.ResourceFactory.CreateBuffer(
                new BufferDescription(allocSize, BufferUsage.Staging));

            return Util.AssertSubtype<DeviceBuffer, MtlBuffer>(staging);
        }

        private void activateGraphicsResourceSet(uint slot, BoundResourceSetInfo brsi)
        {
            Debug.Assert(renderEncoderActive);
            var mtlRs = Util.AssertSubtype<ResourceSet, MtlResourceSet>(brsi.Set);
            var layout = mtlRs.Layout;
            uint dynamicOffsetIndex = 0;

            // Compute all three base offsets in a single pass over the layouts array.
            getResourceSlotBases(slot, true, out uint baseBuffer, out uint baseTexture, out uint baseSampler);

            for (int i = 0; i < mtlRs.Resources.Length; i++)
            {
                var bindingInfo = layout.GetBindingInfo(i);
                var resource = mtlRs.Resources[i];
                uint bufferOffset = 0;

                if (bindingInfo.DynamicBuffer)
                {
                    bufferOffset = brsi.Offsets.Get(dynamicOffsetIndex);
                    dynamicOffsetIndex += 1;
                }

                switch (bindingInfo.Kind)
                {
                    case ResourceKind.UniformBuffer:
                    {
                        var range = Util.GetBufferRange(resource, bufferOffset);
                        bindBuffer(range, baseBuffer, bindingInfo.Slot, bindingInfo.Stages);
                        break;
                    }

                    case ResourceKind.TextureReadOnly:
                        var texView = Util.GetTextureView(gd, resource);
                        var mtlTexView = Util.AssertSubtype<TextureView, MtlTextureView>(texView);
                        bindTexture(mtlTexView, baseTexture, bindingInfo.Slot, bindingInfo.Stages);
                        break;

                    case ResourceKind.TextureReadWrite:
                        var texViewRw = Util.GetTextureView(gd, resource);
                        var mtlTexViewRw = Util.AssertSubtype<TextureView, MtlTextureView>(texViewRw);
                        bindTexture(mtlTexViewRw, baseTexture, bindingInfo.Slot, bindingInfo.Stages);
                        break;

                    case ResourceKind.Sampler:
                        var mtlSampler = Util.AssertSubtype<IBindableResource, MtlSampler>(resource);
                        bindSampler(mtlSampler, baseSampler, bindingInfo.Slot, bindingInfo.Stages);
                        break;

                    case ResourceKind.StructuredBufferReadOnly:
                    {
                        var range = Util.GetBufferRange(resource, bufferOffset);
                        bindBuffer(range, baseBuffer, bindingInfo.Slot, bindingInfo.Stages);
                        break;
                    }

                    case ResourceKind.StructuredBufferReadWrite:
                    {
                        var range = Util.GetBufferRange(resource, bufferOffset);
                        bindBuffer(range, baseBuffer, bindingInfo.Slot, bindingInfo.Stages);
                        break;
                    }

                    default:
                        throw Illegal.Value<ResourceKind>();
                }
            }
        }

        private void activateComputeResourceSet(uint slot, BoundResourceSetInfo brsi)
        {
            Debug.Assert(computeEncoderActive);
            var mtlRs = Util.AssertSubtype<ResourceSet, MtlResourceSet>(brsi.Set);
            var layout = mtlRs.Layout;
            uint dynamicOffsetIndex = 0;

            // Compute all three base offsets in a single pass over the layouts array.
            getResourceSlotBases(slot, false, out uint baseBuffer, out uint baseTexture, out uint baseSampler);

            for (int i = 0; i < mtlRs.Resources.Length; i++)
            {
                var bindingInfo = layout.GetBindingInfo(i);
                var resource = mtlRs.Resources[i];
                uint bufferOffset = 0;

                if (bindingInfo.DynamicBuffer)
                {
                    bufferOffset = brsi.Offsets.Get(dynamicOffsetIndex);
                    dynamicOffsetIndex += 1;
                }

                switch (bindingInfo.Kind)
                {
                    case ResourceKind.UniformBuffer:
                    {
                        var range = Util.GetBufferRange(resource, bufferOffset);
                        bindBuffer(range, baseBuffer, bindingInfo.Slot, bindingInfo.Stages);
                        break;
                    }

                    case ResourceKind.TextureReadOnly:
                        var texView = Util.GetTextureView(gd, resource);
                        var mtlTexView = Util.AssertSubtype<TextureView, MtlTextureView>(texView);
                        bindTexture(mtlTexView, baseTexture, bindingInfo.Slot, bindingInfo.Stages);
                        break;

                    case ResourceKind.TextureReadWrite:
                        var texViewRw = Util.GetTextureView(gd, resource);
                        var mtlTexViewRw = Util.AssertSubtype<TextureView, MtlTextureView>(texViewRw);
                        bindTexture(mtlTexViewRw, baseTexture, bindingInfo.Slot, bindingInfo.Stages);
                        break;

                    case ResourceKind.Sampler:
                        var mtlSampler = Util.AssertSubtype<IBindableResource, MtlSampler>(resource);
                        bindSampler(mtlSampler, baseSampler, bindingInfo.Slot, bindingInfo.Stages);
                        break;

                    case ResourceKind.StructuredBufferReadOnly:
                    {
                        var range = Util.GetBufferRange(resource, bufferOffset);
                        bindBuffer(range, baseBuffer, bindingInfo.Slot, bindingInfo.Stages);
                        break;
                    }

                    case ResourceKind.StructuredBufferReadWrite:
                    {
                        var range = Util.GetBufferRange(resource, bufferOffset);
                        bindBuffer(range, baseBuffer, bindingInfo.Slot, bindingInfo.Stages);
                        break;
                    }

                    default:
                        throw Illegal.Value<ResourceKind>();
                }
            }
        }

        private void bindBuffer(DeviceBufferRange range, uint baseBuffer, uint slot, ShaderStages stages)
        {
            var mtlBuffer = Util.AssertSubtype<DeviceBuffer, MtlBuffer>(range.Buffer);

            if (stages == ShaderStages.Compute)
            {
                int index = (int)(slot + baseBuffer);
                uint gen = bufferBindGeneration;

                if (index < MaxBoundBufferSlots
                    && boundComputeBufferGen[index] == gen
                    && boundComputeBufferSlots[index].Equals(range))
                    return;

                cce.setBuffer(mtlBuffer.DeviceBuffer, range.Offset, slot + baseBuffer);

                if (index < MaxBoundBufferSlots)
                {
                    boundComputeBufferSlots[index] = range;
                    boundComputeBufferGen[index] = gen;
                }
            }
            else
            {
                if ((stages & ShaderStages.Vertex) == ShaderStages.Vertex)
                {
                    UIntPtr mtlIndex = graphicsPipeline.ResourceBindingModel == ResourceBindingModel.Improved
                        ? slot + baseBuffer
                        : slot + vertexBufferCount + baseBuffer;
                    int index = (int)(uint)mtlIndex;
                    uint gen = bufferBindGeneration;

                    bool cached = index < MaxBoundBufferSlots
                        && boundVertexBufferGen[index] == gen;

                    if (!cached || boundVertexBufferSlots[index].Buffer != range.Buffer)
                    {
                        rce.setVertexBuffer(mtlBuffer.DeviceBuffer, range.Offset, mtlIndex);
                        if (index < MaxBoundBufferSlots)
                        {
                            boundVertexBufferSlots[index] = range;
                            boundVertexBufferGen[index] = gen;
                        }
                    }
                    else if (!range.Equals(boundVertexBufferSlots[index]))
                    {
                        rce.setVertexBufferOffset(range.Offset, mtlIndex);
                        if (index < MaxBoundBufferSlots)
                            boundVertexBufferSlots[index] = range;
                    }
                }

                if ((stages & ShaderStages.Fragment) == ShaderStages.Fragment)
                {
                    int index = (int)(slot + baseBuffer);
                    uint gen = bufferBindGeneration;

                    bool cached = index < MaxBoundBufferSlots
                        && boundFragmentBufferGen[index] == gen;

                    if (!cached || boundFragmentBufferSlots[index].Buffer != range.Buffer)
                    {
                        rce.setFragmentBuffer(mtlBuffer.DeviceBuffer, range.Offset, slot + baseBuffer);
                        if (index < MaxBoundBufferSlots)
                        {
                            boundFragmentBufferSlots[index] = range;
                            boundFragmentBufferGen[index] = gen;
                        }
                    }
                    else if (!range.Equals(boundFragmentBufferSlots[index]))
                    {
                        rce.setFragmentBufferOffset(range.Offset, slot + baseBuffer);
                        if (index < MaxBoundBufferSlots)
                            boundFragmentBufferSlots[index] = range;
                    }
                }
            }
        }

        private void bindTexture(MtlTextureView mtlTexView, uint baseTexture, uint slot, ShaderStages stages)
        {
            int index = (int)(slot + baseTexture);
            IntPtr nativePtr = mtlTexView.TargetDeviceTexture.NativePtr;
            uint gen = textureBindGeneration;

            if (stages == ShaderStages.Compute)
            {
                if (index >= MaxBoundTextureSlots
                    || boundComputeTextureGen[index] != gen
                    || boundComputeTextureSlots[index] != nativePtr)
                {
                    cce.setTexture(mtlTexView.TargetDeviceTexture, (UIntPtr)(slot + baseTexture));
                    if (index < MaxBoundTextureSlots)
                    {
                        boundComputeTextureSlots[index] = nativePtr;
                        boundComputeTextureGen[index] = gen;
                    }
                }
            }

            if ((stages & ShaderStages.Vertex) == ShaderStages.Vertex)
            {
                if (index >= MaxBoundTextureSlots
                    || boundVertexTextureGen[index] != gen
                    || boundVertexTextureSlots[index] != nativePtr)
                {
                    rce.setVertexTexture(mtlTexView.TargetDeviceTexture, (UIntPtr)(slot + baseTexture));
                    if (index < MaxBoundTextureSlots)
                    {
                        boundVertexTextureSlots[index] = nativePtr;
                        boundVertexTextureGen[index] = gen;
                    }
                }
            }

            if ((stages & ShaderStages.Fragment) == ShaderStages.Fragment)
            {
                if (index >= MaxBoundTextureSlots
                    || boundFragmentTextureGen[index] != gen
                    || boundFragmentTextureSlots[index] != nativePtr)
                {
                    rce.setFragmentTexture(mtlTexView.TargetDeviceTexture, (UIntPtr)(slot + baseTexture));
                    if (index < MaxBoundTextureSlots)
                    {
                        boundFragmentTextureSlots[index] = nativePtr;
                        boundFragmentTextureGen[index] = gen;
                    }
                }
            }
        }

        private void bindSampler(MtlSampler mtlSampler, uint baseSampler, uint slot, ShaderStages stages)
        {
            int index = (int)(slot + baseSampler);
            IntPtr nativePtr = mtlSampler.DeviceSampler.NativePtr;
            uint gen = samplerBindGeneration;

            if (stages == ShaderStages.Compute)
            {
                if (index >= MaxBoundSamplerSlots
                    || boundComputeSamplerGen[index] != gen
                    || boundComputeSamplerSlots[index] != nativePtr)
                {
                    cce.setSamplerState(mtlSampler.DeviceSampler, (UIntPtr)(slot + baseSampler));
                    if (index < MaxBoundSamplerSlots)
                    {
                        boundComputeSamplerSlots[index] = nativePtr;
                        boundComputeSamplerGen[index] = gen;
                    }
                }
            }

            if ((stages & ShaderStages.Vertex) == ShaderStages.Vertex)
            {
                if (index >= MaxBoundSamplerSlots
                    || boundVertexSamplerGen[index] != gen
                    || boundVertexSamplerSlots[index] != nativePtr)
                {
                    rce.setVertexSamplerState(mtlSampler.DeviceSampler, (UIntPtr)(slot + baseSampler));
                    if (index < MaxBoundSamplerSlots)
                    {
                        boundVertexSamplerSlots[index] = nativePtr;
                        boundVertexSamplerGen[index] = gen;
                    }
                }
            }

            if ((stages & ShaderStages.Fragment) == ShaderStages.Fragment)
            {
                if (index >= MaxBoundSamplerSlots
                    || boundFragmentSamplerGen[index] != gen
                    || boundFragmentSamplerSlots[index] != nativePtr)
                {
                    rce.setFragmentSamplerState(mtlSampler.DeviceSampler, (UIntPtr)(slot + baseSampler));
                    if (index < MaxBoundSamplerSlots)
                    {
                        boundFragmentSamplerSlots[index] = nativePtr;
                        boundFragmentSamplerGen[index] = gen;
                    }
                }
            }
        }

        /// <summary>
        ///     Computes all three resource slot bases in a single loop instead of three separate loops.
        /// </summary>
        private void getResourceSlotBases(uint set, bool graphics,
            out uint bufferBase, out uint textureBase, out uint samplerBase)
        {
            var layouts = graphics ? graphicsPipeline.ResourceLayouts : computePipeline.ResourceLayouts;
            bufferBase = 0;
            textureBase = 0;
            samplerBase = 0;

            for (int i = 0; i < set; i++)
            {
                Debug.Assert(layouts[i] != null);
                bufferBase += layouts[i].BufferCount;
                textureBase += layouts[i].TextureCount;
                samplerBase += layouts[i].SamplerCount;
            }
        }

        private bool ensureRenderPass()
        {
            Debug.Assert(mtlFramebuffer != null);
            ensureNoBlitEncoder();
            ensureNoComputeEncoder();
            return renderEncoderActive || beginCurrentRenderPass();
        }

        private bool beginCurrentRenderPass()
        {
            if (mtlFramebuffer is MtlSwapchainFramebuffer swapchainFramebuffer && !swapchainFramebuffer.EnsureDrawableAvailable())
                return false;

            var rpDesc = mtlFramebuffer.CreateRenderPassDescriptor();

            for (uint i = 0; i < clearColors.Length; i++)
            {
                if (clearColors[i] != null)
                {
                    var attachment = rpDesc.colorAttachments[0];
                    attachment.loadAction = MTLLoadAction.Clear;
                    var c = clearColors[i].Value;
                    attachment.clearColor = new MTLClearColor(c.R, c.G, c.B, c.A);
                    clearColors[i] = null;
                }
            }

            if (clearDepth != null)
            {
                var depthAttachment = rpDesc.depthAttachment;
                depthAttachment.loadAction = MTLLoadAction.Clear;
                depthAttachment.clearDepth = clearDepth.Value.depth;

                if (mtlFramebuffer.DepthTarget != null && FormatHelpers.IsStencilFormat(mtlFramebuffer.DepthTarget.Value.Target.Format))
                {
                    var stencilAttachment = rpDesc.stencilAttachment;
                    stencilAttachment.loadAction = MTLLoadAction.Clear;
                    stencilAttachment.clearStencil = clearDepth.Value.stencil;
                }

                clearDepth = null;
            }

            using (NSAutoreleasePool.Begin())
            {
                rce = cb.renderCommandEncoderWithDescriptor(rpDesc);
                ObjectiveCRuntime.retain(rce.NativePtr);
            }

            ObjectiveCRuntime.release(rpDesc.NativePtr);
            currentFramebufferEverActive = true;

            return true;
        }

        private void ensureNoRenderPass()
        {
            if (renderEncoderActive) endCurrentRenderPass();

            Debug.Assert(!renderEncoderActive);
        }

        private void endCurrentRenderPass()
        {
            rce.endEncoding();
            ObjectiveCRuntime.release(rce.NativePtr);
            rce = default;

            lastGraphicsPipeline = null;

            // Invalidate all graphics binding caches via generation bump — O(1) instead
            // of clearing 6 dictionaries (O(n) with allocation churn).
            bufferBindGeneration++;
            textureBindGeneration++;
            samplerBindGeneration++;

            Util.ClearArray(graphicsResourceSetsActive);
            Util.ClearArray(vertexBuffersActive);
            Util.ClearArray(vbOffsetsActive);

            Util.ClearArray(activeScissorRects);

            viewportsChanged = true;
        }

        private void ensureBlitEncoder()
        {
            if (!blitEncoderActive)
            {
                ensureNoRenderPass();
                ensureNoComputeEncoder();

                using (NSAutoreleasePool.Begin())
                {
                    bce = cb.blitCommandEncoder();
                    ObjectiveCRuntime.retain(bce.NativePtr);
                }
            }

            Debug.Assert(blitEncoderActive);
            Debug.Assert(!renderEncoderActive);
            Debug.Assert(!computeEncoderActive);
        }

        private void ensureNoBlitEncoder()
        {
            if (blitEncoderActive)
            {
                bce.endEncoding();
                ObjectiveCRuntime.release(bce.NativePtr);
                bce = default;
            }

            Debug.Assert(!blitEncoderActive);
        }

        private void ensureComputeEncoder()
        {
            if (!computeEncoderActive)
            {
                ensureNoBlitEncoder();
                ensureNoRenderPass();

                using (NSAutoreleasePool.Begin())
                {
                    cce = cb.computeCommandEncoder();
                    ObjectiveCRuntime.retain(cce.NativePtr);
                }
            }

            Debug.Assert(computeEncoderActive);
            Debug.Assert(!renderEncoderActive);
            Debug.Assert(!blitEncoderActive);
        }

        private void ensureNoComputeEncoder()
        {
            if (computeEncoderActive)
            {
                cce.endEncoding();
                ObjectiveCRuntime.release(cce.NativePtr);
                cce = default;

                // Invalidate compute binding caches via generation bump — O(1).
                bufferBindGeneration++;
                textureBindGeneration++;
                samplerBindGeneration++;
                lastComputePipeline = null;

                Util.ClearArray(computeResourceSetsActive);
            }

            Debug.Assert(!computeEncoderActive);
        }

        private protected override void ClearColorTargetCore(uint index, RgbaFloat clearColor)
        {
            ensureNoRenderPass();
            clearColors[index] = clearColor;
        }

        private protected override void ClearDepthStencilCore(float depth, byte stencil)
        {
            ensureNoRenderPass();
            clearDepth = (depth, stencil);
        }

        private protected override void DrawCore(uint vertexCount, uint instanceCount, uint vertexStart, uint instanceStart)
        {
            if (preDrawCommand())
            {
                if (instanceStart == 0)
                {
                    rce.drawPrimitives(
                        graphicsPipeline.PrimitiveType,
                        vertexStart,
                        vertexCount,
                        instanceCount);
                }
                else
                {
                    rce.drawPrimitives(
                        graphicsPipeline.PrimitiveType,
                        vertexStart,
                        vertexCount,
                        instanceCount,
                        instanceStart);
                }
            }
        }

        private protected override void DrawIndexedCore(uint indexCount, uint instanceCount, uint indexStart, int vertexOffset, uint instanceStart)
        {
            if (preDrawCommand())
            {
                uint indexSize = indexType == MTLIndexType.UInt16 ? 2u : 4u;
                uint indexBufferOffset = indexSize * indexStart + ibOffset;

                if (vertexOffset == 0 && instanceStart == 0)
                {
                    rce.drawIndexedPrimitives(
                        graphicsPipeline.PrimitiveType,
                        indexCount,
                        indexType,
                        indexBuffer.DeviceBuffer,
                        indexBufferOffset,
                        instanceCount);
                }
                else
                {
                    rce.drawIndexedPrimitives(
                        graphicsPipeline.PrimitiveType,
                        indexCount,
                        indexType,
                        indexBuffer.DeviceBuffer,
                        indexBufferOffset,
                        instanceCount,
                        vertexOffset,
                        instanceStart);
                }
            }
        }

        private protected override void SetPipelineCore(Pipeline pipeline)
        {
            if (pipeline.IsComputePipeline && computePipeline != pipeline)
            {
                computePipeline = Util.AssertSubtype<Pipeline, MtlPipeline>(pipeline);
                computeResourceSetCount = (uint)computePipeline.ResourceLayouts.Length;
                Util.EnsureArrayMinimumSize(ref computeResourceSets, computeResourceSetCount);
                Util.EnsureArrayMinimumSize(ref computeResourceSetsActive, computeResourceSetCount);
                Util.ClearArray(computeResourceSetsActive);
            }
            else if (!pipeline.IsComputePipeline && graphicsPipeline != pipeline)
            {
                graphicsPipeline = Util.AssertSubtype<Pipeline, MtlPipeline>(pipeline);
                graphicsResourceSetCount = (uint)graphicsPipeline.ResourceLayouts.Length;
                Util.EnsureArrayMinimumSize(ref graphicsResourceSets, graphicsResourceSetCount);
                Util.EnsureArrayMinimumSize(ref graphicsResourceSetsActive, graphicsResourceSetCount);
                Util.ClearArray(graphicsResourceSetsActive);

                nonVertexBufferCount = graphicsPipeline.NonVertexBufferCount;

                vertexBufferCount = graphicsPipeline.VertexBufferCount;
                Util.EnsureArrayMinimumSize(ref vertexBuffers, vertexBufferCount);
                Util.EnsureArrayMinimumSize(ref vbOffsets, vertexBufferCount);
                Util.EnsureArrayMinimumSize(ref vertexBuffersActive, vertexBufferCount);
                Util.EnsureArrayMinimumSize(ref vbOffsetsActive, vertexBufferCount);
                Util.ClearArray(vertexBuffersActive);
                Util.ClearArray(vbOffsetsActive);
            }
        }

        private protected override void UpdateBufferCore(DeviceBuffer buffer, uint bufferOffsetInBytes, IntPtr source, uint sizeInBytes)
        {
            bool useComputeCopy = bufferOffsetInBytes % 4 != 0
                                  || (sizeInBytes % 4 != 0 && bufferOffsetInBytes != 0 && sizeInBytes != buffer.SizeInBytes);

            var dstMtlBuffer = Util.AssertSubtype<DeviceBuffer, MtlBuffer>(buffer);
            var staging = getFreeStagingBuffer(sizeInBytes);

            gd.UpdateBuffer(staging, 0, source, sizeInBytes);

            if (useComputeCopy)
                CopyBufferCore(staging, 0, buffer, bufferOffsetInBytes, sizeInBytes);
            else
            {
                Debug.Assert(bufferOffsetInBytes % 4 == 0);
                uint sizeRoundFactor = (4 - sizeInBytes % 4) % 4;
                ensureBlitEncoder();
                bce.copy(
                    staging.DeviceBuffer, UIntPtr.Zero,
                    dstMtlBuffer.DeviceBuffer, bufferOffsetInBytes,
                    sizeInBytes + sizeRoundFactor);
            }

            lock (submittedCommandsLock)
                submittedStagingBuffers.Add(cb, staging);
        }

        private protected override void GenerateMipmapsCore(Texture texture)
        {
            Debug.Assert(texture.MipLevels > 1);
            ensureBlitEncoder();
            var mtlTex = Util.AssertSubtype<Texture, MtlTexture>(texture);
            bce.generateMipmapsForTexture(mtlTex.DeviceTexture);
        }

        private protected override void SetIndexBufferCore(DeviceBuffer buffer, IndexFormat format, uint offset)
        {
            indexBuffer = Util.AssertSubtype<DeviceBuffer, MtlBuffer>(buffer);
            ibOffset = offset;
            indexType = MtlFormats.VdToMtlIndexFormat(format);
        }

        private protected override void SetVertexBufferCore(uint index, DeviceBuffer buffer, uint offset)
        {
            Util.EnsureArrayMinimumSize(ref vertexBuffers, index + 1);
            Util.EnsureArrayMinimumSize(ref vbOffsets, index + 1);
            Util.EnsureArrayMinimumSize(ref vertexBuffersActive, index + 1);
            Util.EnsureArrayMinimumSize(ref vbOffsetsActive, index + 1);

            if (vertexBuffers[index] != buffer)
            {
                var mtlBuffer = Util.AssertSubtype<DeviceBuffer, MtlBuffer>(buffer);
                vertexBuffers[index] = mtlBuffer;
                vertexBuffersActive[index] = false;
            }

            if (vbOffsets[index] != offset)
            {
                vbOffsets[index] = offset;
                vbOffsetsActive[index] = false;
            }
        }

        private protected override void PushDebugGroupCore(string name)
        {
            var nsName = NSString.New(name);
            if (!bce.IsNull)
                bce.pushDebugGroup(nsName);
            else if (!cce.IsNull)
                cce.pushDebugGroup(nsName);
            else if (!rce.IsNull) rce.pushDebugGroup(nsName);

            ObjectiveCRuntime.release(nsName);
        }

        private protected override void PopDebugGroupCore()
        {
            if (!bce.IsNull)
                bce.popDebugGroup();
            else if (!cce.IsNull)
                cce.popDebugGroup();
            else if (!rce.IsNull) rce.popDebugGroup();
        }

        private protected override void InsertDebugMarkerCore(string name)
        {
            var nsName = NSString.New(name);
            if (!bce.IsNull)
                bce.insertDebugSignpost(nsName);
            else if (!cce.IsNull)
                cce.insertDebugSignpost(nsName);
            else if (!rce.IsNull) rce.insertDebugSignpost(nsName);

            ObjectiveCRuntime.release(nsName);
        }
    }
}
