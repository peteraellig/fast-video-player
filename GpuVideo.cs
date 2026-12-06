using System.Runtime.InteropServices;
using FFmpeg.AutoGen;
using Vortice.Vulkan;
using static Vortice.Vulkan.Vulkan;

namespace CuePlayer;

/// <summary>
/// The shared Vulkan device (FFmpeg's) with the UYVY compute shaders. FFmpeg's decoders run on this device (ProRes: three R16
/// images per picture; H.264 / HEVC / VP9: one two-plane 4:2:0 image, NV12 or P010); one <see cref="Converter"/> per open file turns
/// the pictures into UYVY in normal memory.
///
/// Rule: every call that can submit to the GPU queue - the decoder's send / receive / free and our submit - runs under
/// <see cref="Lock"/> (two decks decode at the same time). The decoders run with one thread, so FFmpeg submits only inside those calls.
/// The struct offsets below follow libavutil/hwcontext_vulkan.h of FFmpeg 8.1 (the DLLs we ship).
/// </summary>
internal sealed unsafe class GpuVideo
{
    public static readonly object Lock = new();

    private static GpuVideo? _instance;
    private static bool _failed;

    public AVBufferRef* Device;
    private VkPhysicalDevice _phys;
    private VkInstanceApi _ia = null!;
    private VkDeviceApi _da = null!;
    private VkQueue _queue;
    private uint _family;
    private Pipe _prores, _yuv420, _planar;

    /// <summary>GPU name (for the log).</summary>
    public string Name = "";

    /// <summary>One compute shader with its descriptor set layout (storage images / buffers) and push constant size.</summary>
    private struct Pipe { public VkDescriptorSetLayout Set; public VkPipelineLayout Layout; public VkPipeline Pipeline; }

    /// <summary>Null = no usable GPU (the reason is in the log once); the files are then decoded on the CPU.</summary>
    public static GpuVideo? Get()
    {
        lock (Lock)
        {
            if (_instance != null || _failed) return _instance;
            try
            {
                var g = new GpuVideo();
                g.Init();
                _instance = g;
                Log.Write($"GPU ready (Vulkan, {g.Name}): ProRes decoding, scaling of every picture");
            }
            catch (Exception e) { _failed = true; Log.Write("no GPU decoding, using the CPU: " + e.Message); }
            return _instance;
        }
    }

    private static void Ok(VkResult r, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (r != VkResult.Success) throw new InvalidOperationException($"Vulkan {r} (line {line})");
    }

    private void Init()
    {
        AVBufferRef* dev = null;
        if (ffmpeg.av_hwdevice_ctx_create(&dev, AVHWDeviceType.AV_HWDEVICE_TYPE_VULKAN, null, null, 0) < 0)
            throw new InvalidOperationException("FFmpeg cannot open a Vulkan device");
        Device = dev;
        // AVVulkanDeviceContext: alloc, get_proc_addr, inst, phys_dev, act_dev
        var hw = (nint*)((AVHWDeviceContext*)dev->data)->hwctx;
        Ok(vkInitialize(null));
        var inst = new VkInstance(hw[2]);
        _phys = new VkPhysicalDevice(hw[3]);
        var device = new VkDevice(hw[4]);
        _ia = GetApi(inst);
        _da = GetApi(inst, device);
        VkPhysicalDeviceProperties props;
        _ia.vkGetPhysicalDeviceProperties(_phys, &props);
        Name = Marshal.PtrToStringUTF8((IntPtr)props.deviceName) ?? "?";

        uint n = 0;
        _ia.vkGetPhysicalDeviceQueueFamilyProperties(_phys, &n, null);
        var qp = stackalloc VkQueueFamilyProperties[(int)n];
        _ia.vkGetPhysicalDeviceQueueFamilyProperties(_phys, &n, qp);
        bool found = false;
        for (uint i = 0; i < n; i++)
            if ((qp[i].queueFlags & VkQueueFlags.Compute) != 0)
            {
                _family = i; found = true;
                if ((qp[i].queueFlags & VkQueueFlags.Graphics) == 0) break;   // a compute-only queue if there is one
            }
        if (!found) throw new InvalidOperationException("no compute queue");
        VkQueue queue;
        _da.vkGetDeviceQueue(_family, 0, &queue);
        _queue = queue;

        // ProRes: three R16 storage images (Y, U, V) -> buffer; 4:2:0: buffer with both planes -> buffer
        _prores = MakePipe("prores_uyvy.spv", [VkDescriptorType.StorageImage, VkDescriptorType.StorageImage, VkDescriptorType.StorageImage, VkDescriptorType.StorageBuffer], 36);
        _yuv420 = MakePipe("yuv420_uyvy.spv", [VkDescriptorType.StorageBuffer, VkDescriptorType.StorageBuffer], 44);
        // planar YUV decoded on the CPU, uploaded: buffer -> buffer (scaling only)
        _planar = MakePipe("planar_uyvy.spv", [VkDescriptorType.StorageBuffer, VkDescriptorType.StorageBuffer], 72);
    }

    private Pipe MakePipe(string spvName, VkDescriptorType[] types, uint pushBytes)
    {
        using var res = typeof(GpuVideo).Assembly.GetManifestResourceStream(spvName) ?? throw new InvalidOperationException("shader missing: " + spvName);
        var spv = new byte[res.Length];
        res.ReadExactly(spv);
        VkShaderModule module;
        fixed (byte* code = spv)
        {
            var smci = new VkShaderModuleCreateInfo { sType = VkStructureType.ShaderModuleCreateInfo, codeSize = (nuint)spv.Length, pCode = (uint*)code };
            Ok(_da.vkCreateShaderModule(&smci, &module));
        }
        var bindings = stackalloc VkDescriptorSetLayoutBinding[types.Length];
        for (int i = 0; i < types.Length; i++)
            bindings[i] = new VkDescriptorSetLayoutBinding { binding = (uint)i, descriptorCount = 1, stageFlags = VkShaderStageFlags.Compute, descriptorType = types[i] };
        var slci = new VkDescriptorSetLayoutCreateInfo { sType = VkStructureType.DescriptorSetLayoutCreateInfo, bindingCount = (uint)types.Length, pBindings = bindings };
        VkDescriptorSetLayout setLayout;
        Ok(_da.vkCreateDescriptorSetLayout(&slci, &setLayout));
        var range = new VkPushConstantRange { stageFlags = VkShaderStageFlags.Compute, size = pushBytes };
        var plci = new VkPipelineLayoutCreateInfo { sType = VkStructureType.PipelineLayoutCreateInfo, setLayoutCount = 1, pSetLayouts = &setLayout, pushConstantRangeCount = 1, pPushConstantRanges = &range };
        VkPipelineLayout layout;
        Ok(_da.vkCreatePipelineLayout(&plci, null, &layout));
        var main = Marshal.StringToHGlobalAnsi("main");
        var cpci = new VkComputePipelineCreateInfo
        {
            sType = VkStructureType.ComputePipelineCreateInfo,
            layout = layout,
            stage = new VkPipelineShaderStageCreateInfo { sType = VkStructureType.PipelineShaderStageCreateInfo, stage = VkShaderStageFlags.Compute, module = module, pName = (byte*)main },
        };
        Ok(_da.vkCreateComputePipeline(cpci, out var pipeline));
        Marshal.FreeHGlobal(main);
        _da.vkDestroyShaderModule(module, null);
        return new Pipe { Set = setLayout, Layout = layout, Pipeline = pipeline };
    }
    /// <summary>One file's command buffer and buffers; used by that file's reader thread only.</summary>
    public sealed class Converter : IDisposable
    {
        private readonly GpuVideo _g;
        private readonly int _w, _h;
        private readonly ulong _size;
        private VkCommandPool _cmdPool;
        private VkCommandBuffer _cb;
        private VkFence _fence;
        private VkDescriptorPool _pool;
        private VkDescriptorSet _setProRes, _set420, _setPlanar;
        private VkBuffer _up;              // upload buffer for CPU pictures (host visible)
        private VkDeviceMemory _upMem;
        private ulong _upSize;
        private byte* _upMapped;
        private VkBuffer _gpu, _host, _in;
        private VkDeviceMemory _gpuMem, _hostMem, _inMem;
        private ulong _inSize;
        private byte* _mapped;
        private readonly Dictionary<ulong, VkImageView> _views = [];
        private bool _stuck;   // the GPU did not finish: its objects must not be freed

        public Converter(GpuVideo g, int w, int h)
        {
            _g = g; _w = w; _h = h; _size = (ulong)w * (ulong)h * 2;
            var da = g._da;
            lock (Lock)
            {
                Ok(da.vkCreateCommandPool(VkCommandPoolCreateFlags.ResetCommandBuffer, g._family, out _cmdPool));
                Ok(da.vkAllocateCommandBuffer(_cmdPool, out _cb));
                Ok(da.vkCreateFence(out _fence));
                var sizes = stackalloc VkDescriptorPoolSize[2];
                sizes[0] = new VkDescriptorPoolSize { type = VkDescriptorType.StorageImage, descriptorCount = 3 };
                sizes[1] = new VkDescriptorPoolSize { type = VkDescriptorType.StorageBuffer, descriptorCount = 5 };
                var dpci = new VkDescriptorPoolCreateInfo { sType = VkStructureType.DescriptorPoolCreateInfo, maxSets = 3, poolSizeCount = 2, pPoolSizes = sizes };
                VkDescriptorPool pool;
                Ok(da.vkCreateDescriptorPool(&dpci, null, &pool));
                _pool = pool;
                var layouts = stackalloc VkDescriptorSetLayout[3] { g._prores.Set, g._yuv420.Set, g._planar.Set };
                var dsai = new VkDescriptorSetAllocateInfo { sType = VkStructureType.DescriptorSetAllocateInfo, descriptorPool = pool, descriptorSetCount = 3, pSetLayouts = layouts };
                var sets = stackalloc VkDescriptorSet[3];
                Ok(da.vkAllocateDescriptorSets(&dsai, sets));
                _setProRes = sets[0]; _set420 = sets[1]; _setPlanar = sets[2];
                (_gpu, _gpuMem) = Buffer(_size, VkBufferUsageFlags.StorageBuffer | VkBufferUsageFlags.TransferSrc, VkMemoryPropertyFlags.DeviceLocal);
                // cached host memory: reading it back with the CPU is fast (uncached memory was the slow part of the plain download)
                (_host, _hostMem) = Buffer(_size, VkBufferUsageFlags.TransferDst, VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent | VkMemoryPropertyFlags.HostCached);
                void* mapped;
                Ok(da.vkMapMemory(_hostMem, 0, _size, 0, &mapped));
                _mapped = (byte*)mapped;
            }
        }

        private (VkBuffer, VkDeviceMemory) Buffer(ulong size, VkBufferUsageFlags usage, VkMemoryPropertyFlags want)
        {
            var da = _g._da;
            var ci = new VkBufferCreateInfo { sType = VkStructureType.BufferCreateInfo, size = size, usage = usage, sharingMode = VkSharingMode.Exclusive };
            VkBuffer buf;
            Ok(da.vkCreateBuffer(&ci, &buf));
            da.vkGetBufferMemoryRequirements(buf, out var req);
            VkPhysicalDeviceMemoryProperties props;
            _g._ia.vkGetPhysicalDeviceMemoryProperties(_g._phys, &props);
            for (uint i = 0; i < props.memoryTypeCount; i++)
            {
                if ((req.memoryTypeBits & (1u << (int)i)) == 0 || (props.memoryTypes[(int)i].propertyFlags & want) != want) continue;
                var ai = new VkMemoryAllocateInfo { sType = VkStructureType.MemoryAllocateInfo, allocationSize = req.size, memoryTypeIndex = i };
                VkDeviceMemory mem;
                Ok(da.vkAllocateMemory(&ai, &mem));
                Ok(da.vkBindBufferMemory(buf, mem, 0));
                return (buf, mem);
            }
            throw new InvalidOperationException("no GPU memory of type " + want);
        }

        /// <summary>The decoded picture (AV_PIX_FMT_VULKAN) as UYVY into <paramref name="dst"/>, fitted into the output.</summary>
        public void ToUyvy(AVFrame* f, IntPtr dst, PictureFit fit)
        {
            var da = _g._da;
            var fc = (AVHWFramesContext*)f->hw_frames_ctx->data;
            var sw = fc->sw_format;
            bool prores = sw == AVPixelFormat.AV_PIX_FMT_YUV422P10LE;
            bool wide = sw == AVPixelFormat.AV_PIX_FMT_P010LE;
            if (!prores && !wide && sw != AVPixelFormat.AV_PIX_FMT_NV12) throw new InvalidOperationException("GPU picture is " + sw);
            var vkf = (byte*)f->data[0];                       // AVVkFrame
            var images = (ulong*)vkf;                          // img[8]
            var access = (uint*)(vkf + 204);                   // access[8] (4 bytes each, after the 4-byte "flags" at 200)
            var layouts = (VkImageLayout*)(vkf + 236);         // layout[8]
            var sems = (ulong*)(vkf + 272);                    // sem[8]
            var values = (ulong*)(vkf + 336);                  // sem_value[8]
            int n = 0;
            while (n < 8 && images[n] != 0) n++;
            if (prores && n != 3) throw new InvalidOperationException("ProRes GPU picture is not three planes");
            if (!prores && n is not (1 or 2)) throw new InvalidOperationException($"4:2:0 GPU picture has {n} images");

            // 4:2:0: both planes copied tightly into _in, the UV plane from a 16-byte boundary on
            int pw = f->width, ph = f->height, cw = (pw + 1) / 2, chh = (ph + 1) / 2, bps = wide ? 2 : 1;
            ulong lumaBytes = (ulong)pw * (ulong)ph * (ulong)bps, uvAt = (lumaBytes + 15) & ~15ul;
            ulong need = uvAt + (ulong)cw * 2 * (ulong)chh * (ulong)bps;
            if (prores) WriteProResSet(images);
            else if (need > _inSize) NewInput(need);

            var fence = _fence;
            lock (Lock)
            {
                var begin = new VkCommandBufferBeginInfo { sType = VkStructureType.CommandBufferBeginInfo, flags = VkCommandBufferUsageFlags.OneTimeSubmit };
                Ok(da.vkResetCommandBuffer(_cb, 0));
                Ok(da.vkBeginCommandBuffer(_cb, &begin));
                var newLayout = prores ? VkImageLayout.General : VkImageLayout.TransferSrcOptimal;
                var barriers = stackalloc VkImageMemoryBarrier[n];
                for (int i = 0; i < n; i++)
                    barriers[i] = new VkImageMemoryBarrier { sType = VkStructureType.ImageMemoryBarrier, srcAccessMask = (VkAccessFlags)access[i],
                        dstAccessMask = prores ? VkAccessFlags.ShaderRead : VkAccessFlags.TransferRead, oldLayout = layouts[i], newLayout = newLayout,
                        srcQueueFamilyIndex = ~0u, dstQueueFamilyIndex = ~0u, image = new VkImage(images[i]),
                        subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1) };
                da.vkCmdPipelineBarrier(_cb, VkPipelineStageFlags.AllCommands, prores ? VkPipelineStageFlags.ComputeShader : VkPipelineStageFlags.Transfer, 0, 0, null, 0, null, (uint)n, barriers);
                Pipe pipe;
                VkDescriptorSet set;
                uint pushBytes;
                var push = stackalloc uint[11];
                push[0] = (uint)fit.SrcW; push[1] = (uint)fit.SrcH; push[2] = (uint)(_w / 2); push[3] = (uint)_h;
                push[4] = (uint)fit.X0; push[5] = (uint)fit.Y0; push[6] = (uint)fit.FW; push[7] = (uint)fit.FH;
                if (prores)
                {
                    pipe = _g._prores; set = _setProRes; pushBytes = 36;
                    push[8] = 2;   // 10 -> 8 bit
                }
                else
                {
                    // plane by plane into _in: one two-plane image (plane aspects) or two images (Y, UV)
                    var regions = stackalloc VkBufferImageCopy[2];
                    regions[0] = new VkBufferImageCopy { bufferOffset = 0, imageExtent = new VkExtent3D((uint)pw, (uint)ph, 1),
                        imageSubresource = new VkImageSubresourceLayers(n == 1 ? VkImageAspectFlags.Plane0 : VkImageAspectFlags.Color, 0, 0, 1) };
                    regions[1] = new VkBufferImageCopy { bufferOffset = uvAt, imageExtent = new VkExtent3D((uint)cw, (uint)chh, 1),
                        imageSubresource = new VkImageSubresourceLayers(n == 1 ? VkImageAspectFlags.Plane1 : VkImageAspectFlags.Color, 0, 0, 1) };
                    if (n == 1) da.vkCmdCopyImageToBuffer(_cb, new VkImage(images[0]), VkImageLayout.TransferSrcOptimal, _in, 2, regions);
                    else
                    {
                        da.vkCmdCopyImageToBuffer(_cb, new VkImage(images[0]), VkImageLayout.TransferSrcOptimal, _in, 1, &regions[0]);
                        da.vkCmdCopyImageToBuffer(_cb, new VkImage(images[1]), VkImageLayout.TransferSrcOptimal, _in, 1, &regions[1]);
                    }
                    var tb = new VkMemoryBarrier { sType = VkStructureType.MemoryBarrier, srcAccessMask = VkAccessFlags.TransferWrite, dstAccessMask = VkAccessFlags.ShaderRead };
                    da.vkCmdPipelineBarrier(_cb, VkPipelineStageFlags.Transfer, VkPipelineStageFlags.ComputeShader, 0, 1, &tb, 0, null, 0, null);
                    pipe = _g._yuv420; set = _set420; pushBytes = 44;
                    push[0] = (uint)pw; push[1] = (uint)ph;
                    push[8] = wide ? 1u : 0u; push[9] = (uint)(uvAt / (ulong)bps); push[10] = (uint)(cw * 2);
                }
                da.vkCmdBindPipeline(_cb, VkPipelineBindPoint.Compute, pipe.Pipeline);
                da.vkCmdBindDescriptorSets(_cb, VkPipelineBindPoint.Compute, pipe.Layout, 0, 1, &set, 0, null);
                da.vkCmdPushConstants(_cb, pipe.Layout, VkShaderStageFlags.Compute, 0, pushBytes, push);
                da.vkCmdDispatch(_cb, (uint)((_w / 2 + 7) / 8), (uint)((_h + 7) / 8), 1);
                var mb = new VkMemoryBarrier { sType = VkStructureType.MemoryBarrier, srcAccessMask = VkAccessFlags.ShaderWrite, dstAccessMask = VkAccessFlags.TransferRead };
                da.vkCmdPipelineBarrier(_cb, VkPipelineStageFlags.ComputeShader, VkPipelineStageFlags.Transfer, 0, 1, &mb, 0, null, 0, null);
                var region = new VkBufferCopy { size = _size };
                da.vkCmdCopyBuffer(_cb, _gpu, _host, 1, &region);
                var hb = new VkMemoryBarrier { sType = VkStructureType.MemoryBarrier, srcAccessMask = VkAccessFlags.TransferWrite, dstAccessMask = VkAccessFlags.HostRead };
                da.vkCmdPipelineBarrier(_cb, VkPipelineStageFlags.Transfer, VkPipelineStageFlags.Host, 0, 1, &hb, 0, null, 0, null);
                Ok(da.vkEndCommandBuffer(_cb));

                // FFmpeg's rule for its pictures: wait for each image's timeline semaphore at its value, signal value + 1
                var sem = stackalloc VkSemaphore[n];
                var waitValue = stackalloc ulong[n];
                var signalValue = stackalloc ulong[n];
                var stages = stackalloc VkPipelineStageFlags[n];
                for (int i = 0; i < n; i++) { sem[i] = new VkSemaphore(sems[i]); waitValue[i] = values[i]; signalValue[i] = values[i] + 1; stages[i] = VkPipelineStageFlags.AllCommands; }
                var tl = new VkTimelineSemaphoreSubmitInfo { sType = VkStructureType.TimelineSemaphoreSubmitInfo, waitSemaphoreValueCount = (uint)n, pWaitSemaphoreValues = waitValue,
                    signalSemaphoreValueCount = (uint)n, pSignalSemaphoreValues = signalValue };
                var cb = _cb;
                var submit = new VkSubmitInfo { sType = VkStructureType.SubmitInfo, pNext = &tl, waitSemaphoreCount = (uint)n, pWaitSemaphores = sem, pWaitDstStageMask = stages,
                    commandBufferCount = 1, pCommandBuffers = &cb, signalSemaphoreCount = (uint)n, pSignalSemaphores = sem };
                Ok(da.vkQueueSubmit(_g._queue, 1, &submit, fence));
                for (int i = 0; i < n; i++)
                {
                    values[i]++; layouts[i] = newLayout;
                    access[i] = (uint)(prores ? VkAccessFlags.ShaderRead : VkAccessFlags.TransferRead);
                }
            }
            // waiting outside the lock: the other deck's decoder goes on meanwhile
            var r = da.vkWaitForFences(1, &fence, true, 2_000_000_000);
            if (r != VkResult.Success) { _stuck = true; Ok(r); throw new InvalidOperationException("the GPU did not finish in 2 s"); }
            Ok(da.vkResetFences(1, &fence));
            System.Buffer.MemoryCopy(_mapped, (void*)dst, _size, _size);
        }

        /// <summary>
        /// A planar YUV picture decoded on the CPU (planes p0/p1/p2 with their line sizes) scaled on the GPU into <paramref name="dst"/>
        /// (UYVY, output size, fitted). The planes are copied tightly into a host-visible buffer, then planar_uyvy.comp runs.
        /// Before 0.1.0.63 this scaling ran on the CPU: ~11 ms per UHD picture on the i9, too slow for 2160p50 on Peter's NUC.
        /// </summary>
        public void PlanarToUyvy(byte* p0, byte* p1, byte* p2, int l0, int l1, int l2, int w, int h, int cwShift, int chShift, int bytes,
            float mul, bool full, bool nv, IntPtr dst, PictureFit fit)
        {
            // nv: NV12 / P010 from D3D11VA - p1 holds U/V pairs (cw pairs per row), p2 is not used
            var da = _g._da;
            int cw = (w + (1 << cwShift) - 1) >> cwShift, ch = (h + (1 << chShift) - 1) >> chShift;
            ulong ySamples = (ulong)w * (ulong)h, cSamples = (ulong)cw * (ulong)ch;
            ulong need = (ySamples + 2 * cSamples) * (ulong)bytes + 16;
            if (need > _upSize) NewUpload(need);
            int yRow = w * bytes, cRow = cw * bytes;
            byte* u = _upMapped + ySamples * (ulong)bytes, v = u + cSamples * (ulong)bytes;
            for (int y = 0; y < h; y++) System.Buffer.MemoryCopy(p0 + (long)y * l0, _upMapped + (long)y * yRow, yRow, yRow);
            for (int y = 0; y < ch; y++)
            {
                if (nv) { System.Buffer.MemoryCopy(p1 + (long)y * l1, u + (long)y * 2 * cRow, 2 * cRow, 2 * cRow); continue; }
                System.Buffer.MemoryCopy(p1 + (long)y * l1, u + (long)y * cRow, cRow, cRow);
                System.Buffer.MemoryCopy(p2 + (long)y * l2, v + (long)y * cRow, cRow, cRow);
            }

            var fence = _fence;
            lock (Lock)
            {
                var begin = new VkCommandBufferBeginInfo { sType = VkStructureType.CommandBufferBeginInfo, flags = VkCommandBufferUsageFlags.OneTimeSubmit };
                Ok(da.vkResetCommandBuffer(_cb, 0));
                Ok(da.vkBeginCommandBuffer(_cb, &begin));
                var hostToShader = new VkMemoryBarrier { sType = VkStructureType.MemoryBarrier, srcAccessMask = VkAccessFlags.HostWrite, dstAccessMask = VkAccessFlags.ShaderRead };
                da.vkCmdPipelineBarrier(_cb, VkPipelineStageFlags.Host, VkPipelineStageFlags.ComputeShader, 0, 1, &hostToShader, 0, null, 0, null);
                var push = stackalloc uint[18];
                push[0] = (uint)w; push[1] = (uint)h; push[2] = (uint)(_w / 2); push[3] = (uint)_h;
                push[4] = (uint)fit.X0; push[5] = (uint)fit.Y0; push[6] = (uint)fit.FW; push[7] = (uint)fit.FH;
                push[8] = bytes == 2 ? 1u : 0u; push[9] = (uint)ySamples; push[10] = (uint)(nv ? ySamples + 1 : ySamples + cSamples);
                push[11] = (uint)cw; push[12] = (uint)ch; push[13] = (uint)cwShift; push[14] = (uint)chShift;
                *(float*)&push[15] = mul; push[16] = full ? 1u : 0u; push[17] = nv ? 2u : 1u;
                var pipe = _g._planar;
                var set = _setPlanar;
                da.vkCmdBindPipeline(_cb, VkPipelineBindPoint.Compute, pipe.Pipeline);
                da.vkCmdBindDescriptorSets(_cb, VkPipelineBindPoint.Compute, pipe.Layout, 0, 1, &set, 0, null);
                da.vkCmdPushConstants(_cb, pipe.Layout, VkShaderStageFlags.Compute, 0, 72, push);
                da.vkCmdDispatch(_cb, (uint)((_w / 2 + 7) / 8), (uint)((_h + 7) / 8), 1);
                var mb = new VkMemoryBarrier { sType = VkStructureType.MemoryBarrier, srcAccessMask = VkAccessFlags.ShaderWrite, dstAccessMask = VkAccessFlags.TransferRead };
                da.vkCmdPipelineBarrier(_cb, VkPipelineStageFlags.ComputeShader, VkPipelineStageFlags.Transfer, 0, 1, &mb, 0, null, 0, null);
                var region = new VkBufferCopy { size = _size };
                da.vkCmdCopyBuffer(_cb, _gpu, _host, 1, &region);
                var hb = new VkMemoryBarrier { sType = VkStructureType.MemoryBarrier, srcAccessMask = VkAccessFlags.TransferWrite, dstAccessMask = VkAccessFlags.HostRead };
                da.vkCmdPipelineBarrier(_cb, VkPipelineStageFlags.Transfer, VkPipelineStageFlags.Host, 0, 1, &hb, 0, null, 0, null);
                Ok(da.vkEndCommandBuffer(_cb));
                var cb = _cb;
                var submit = new VkSubmitInfo { sType = VkStructureType.SubmitInfo, commandBufferCount = 1, pCommandBuffers = &cb };
                Ok(da.vkQueueSubmit(_g._queue, 1, &submit, fence));
            }
            var r = da.vkWaitForFences(1, &fence, true, 2_000_000_000);
            if (r != VkResult.Success) { _stuck = true; Ok(r); throw new InvalidOperationException("the GPU did not finish in 2 s"); }
            Ok(da.vkResetFences(1, &fence));
            System.Buffer.MemoryCopy(_mapped, (void*)dst, _size, _size);
        }

        /// <summary>Upload buffer for CPU pictures (grown when needed): GPU memory the CPU can write if there is such (iGPU, ReBAR), else host memory.</summary>
        private void NewUpload(ulong size)
        {
            var da = _g._da;
            lock (Lock)
            {
                if (_upSize > 0) { da.vkDestroyBuffer(_up, null); da.vkFreeMemory(_upMem, null); _upSize = 0; }
                try { (_up, _upMem) = Buffer(size, VkBufferUsageFlags.StorageBuffer, VkMemoryPropertyFlags.DeviceLocal | VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent); }
                catch (InvalidOperationException) { (_up, _upMem) = Buffer(size, VkBufferUsageFlags.StorageBuffer, VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent); }
                void* mapped;
                Ok(da.vkMapMemory(_upMem, 0, size, 0, &mapped));
                _upMapped = (byte*)mapped;
                _upSize = size;
            }
            var bufs = stackalloc VkDescriptorBufferInfo[2];
            bufs[0] = new VkDescriptorBufferInfo { buffer = _up, range = size };
            bufs[1] = new VkDescriptorBufferInfo { buffer = _gpu, range = _size };
            var writes = stackalloc VkWriteDescriptorSet[2];
            for (uint i = 0; i < 2; i++)
                writes[i] = new VkWriteDescriptorSet { sType = VkStructureType.WriteDescriptorSet, dstSet = _setPlanar, dstBinding = i, descriptorCount = 1,
                    descriptorType = VkDescriptorType.StorageBuffer, pBufferInfo = &bufs[i] };
            da.vkUpdateDescriptorSets(2, writes, 0, null);
        }

        /// <summary>ProRes: views of the three images (made once per image, FFmpeg reuses its pool) into the descriptor set.</summary>
        private void WriteProResSet(ulong* images)
        {
            var da = _g._da;
            var infos = stackalloc VkDescriptorImageInfo[3];
            for (int p = 0; p < 3; p++)
            {
                if (!_views.TryGetValue(images[p], out var view))
                {
                    var ivci = new VkImageViewCreateInfo { sType = VkStructureType.ImageViewCreateInfo, image = new VkImage(images[p]), viewType = VkImageViewType.Image2D,
                        format = VkFormat.R16Unorm, subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1) };
                    VkImageView v;
                    Ok(da.vkCreateImageView(&ivci, &v));
                    _views[images[p]] = view = v;
                }
                infos[p] = new VkDescriptorImageInfo { imageView = view, imageLayout = VkImageLayout.General };
            }
            var bi = new VkDescriptorBufferInfo { buffer = _gpu, range = _size };
            var writes = stackalloc VkWriteDescriptorSet[4];
            for (uint i = 0; i < 4; i++)
                writes[i] = new VkWriteDescriptorSet { sType = VkStructureType.WriteDescriptorSet, dstSet = _setProRes, dstBinding = i, descriptorCount = 1,
                    descriptorType = i < 3 ? VkDescriptorType.StorageImage : VkDescriptorType.StorageBuffer, pImageInfo = i < 3 ? &infos[i] : null, pBufferInfo = i == 3 ? &bi : null };
            da.vkUpdateDescriptorSets(4, writes, 0, null);
        }

        /// <summary>4:2:0: the input buffer for the copied planes (grown when a larger picture comes) and its descriptor set.</summary>
        private void NewInput(ulong size)
        {
            var da = _g._da;
            lock (Lock)
            {
                if (_inSize > 0) { da.vkDestroyBuffer(_in, null); da.vkFreeMemory(_inMem, null); _inSize = 0; }
                (_in, _inMem) = Buffer(size, VkBufferUsageFlags.StorageBuffer | VkBufferUsageFlags.TransferDst, VkMemoryPropertyFlags.DeviceLocal);
                _inSize = size;
            }
            var bufs = stackalloc VkDescriptorBufferInfo[2];
            bufs[0] = new VkDescriptorBufferInfo { buffer = _in, range = size };
            bufs[1] = new VkDescriptorBufferInfo { buffer = _gpu, range = _size };
            var writes = stackalloc VkWriteDescriptorSet[2];
            for (uint i = 0; i < 2; i++)
                writes[i] = new VkWriteDescriptorSet { sType = VkStructureType.WriteDescriptorSet, dstSet = _set420, dstBinding = i, descriptorCount = 1,
                    descriptorType = VkDescriptorType.StorageBuffer, pBufferInfo = &bufs[i] };
            da.vkUpdateDescriptorSets(2, writes, 0, null);
        }

        public void Dispose()
        {
            if (_stuck) return;
            var da = _g._da;
            lock (Lock)
            {
                foreach (var v in _views.Values) da.vkDestroyImageView(v, null);
                _views.Clear();
                da.vkDestroyFence(_fence, null);
                da.vkDestroyCommandPool(_cmdPool, null);
                da.vkDestroyDescriptorPool(_pool, null);
                da.vkDestroyBuffer(_gpu, null);
                da.vkFreeMemory(_gpuMem, null);
                da.vkDestroyBuffer(_host, null);
                da.vkFreeMemory(_hostMem, null);   // unmaps too
                if (_inSize > 0) { da.vkDestroyBuffer(_in, null); da.vkFreeMemory(_inMem, null); }
                if (_upSize > 0) { da.vkDestroyBuffer(_up, null); da.vkFreeMemory(_upMem, null); }
            }
        }
    }
}
