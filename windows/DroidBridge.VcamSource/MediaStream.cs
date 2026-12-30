using System;
using System.Runtime.InteropServices;
using System.Threading;
using DirectN;
using DroidBridge.VcamSource.Utilities;

namespace DroidBridge.VcamSource
{
    /// <summary>
    /// 虚拟摄像头视频流：只提供固定 1280×720 NV12@30，从共享帧文件读取最新 NV12 帧。
    /// 改编自 https://github.com/smourier/VCamNetSample (MIT) 的 VCamNetSampleSource/MediaStream.cs。
    /// </summary>
    public class MediaStream : MFAttributes, IMFMediaStream2, IKsControl
    {
        public const int NUM_IMAGE_COLS = SharedFrameReader.Width;
        public const int NUM_IMAGE_ROWS = SharedFrameReader.Height;
        public const int NUM_ALLOCATOR_SAMPLES = 10;

        private readonly object _lock = new();
        private readonly MediaSource _source;
        private readonly SharedFrameReader _reader = new();
        private IComObject<IMFMediaEventQueue>? _queue;
        private IComObject<IMFStreamDescriptor>? _descriptor;
        private IComObject<IMFVideoSampleAllocatorEx>? _allocator;
        private _MF_STREAM_STATE _state;
        private int _sampleFailureReported;
        private long _sampleCount;

        public MediaStream(MediaSource source, uint index)
        {
            ArgumentNullException.ThrowIfNull(source);
            _source = source;

            SetGUID(MFConstants.MF_DEVICESTREAM_STREAM_CATEGORY, KSMedia.PINNAME_VIDEO_CAPTURE).ThrowOnError();
            SetUINT32(MFConstants.MF_DEVICESTREAM_STREAM_ID, index).ThrowOnError();
            SetUINT32(MFConstants.MF_DEVICESTREAM_FRAMESERVER_SHARED, 1).ThrowOnError();
            SetUINT32(MFConstants.MF_DEVICESTREAM_ATTRIBUTE_FRAMESOURCE_TYPES, (uint)_MFFrameSourceTypes.MFFrameSourceTypes_Color).ThrowOnError();

            Functions.MFCreateEventQueue(out var queue).ThrowOnError();
            _queue = new ComObject<IMFMediaEventQueue>(queue);

            var mediaTypes = new IMFMediaType[1];
            Functions.MFCreateMediaType(out var nv12Type).ThrowOnError();
            nv12Type.SetGUID(MFConstants.MF_MT_MAJOR_TYPE, MFConstants.MFMediaType_Video).ThrowOnError();
            nv12Type.SetGUID(MFConstants.MF_MT_SUBTYPE, MFConstants.MFVideoFormat_NV12).ThrowOnError();
            nv12Type.SetSize(MFConstants.MF_MT_FRAME_SIZE, NUM_IMAGE_COLS, NUM_IMAGE_ROWS);
            nv12Type.SetUINT32(MFConstants.MF_MT_DEFAULT_STRIDE, (uint)NUM_IMAGE_COLS).ThrowOnError();
            nv12Type.SetUINT32(MFConstants.MF_MT_INTERLACE_MODE, (uint)_MFVideoInterlaceMode.MFVideoInterlace_Progressive).ThrowOnError();
            nv12Type.SetUINT32(MFConstants.MF_MT_ALL_SAMPLES_INDEPENDENT, 1).ThrowOnError();
            nv12Type.SetRatio(MFConstants.MF_MT_FRAME_RATE, 30, 1);
            nv12Type.SetUINT32(MFConstants.MF_MT_AVG_BITRATE, (uint)(NUM_IMAGE_COLS * 3 * NUM_IMAGE_ROWS * 8 * 30 / 2)).ThrowOnError();
            nv12Type.SetRatio(MFConstants.MF_MT_PIXEL_ASPECT_RATIO, 1, 1);
            mediaTypes[0] = nv12Type;

            Functions.MFCreateStreamDescriptor(index, mediaTypes.Length, mediaTypes, out var descriptor).ThrowOnError();
            descriptor.GetMediaTypeHandler(out var handler).ThrowOnError();
            handler.SetCurrentMediaType(mediaTypes[0]).ThrowOnError();
            _descriptor = new ComObject<IMFStreamDescriptor>(descriptor);
        }

        public HRESULT Start(IMFMediaType? type)
        {
            var queue = _queue;
            var allocator = _allocator;
            if (queue == null || allocator == null)
            {
                return HRESULTS.MF_E_SHUTDOWN;
            }

            if (type != null)
            {
                allocator.Object.InitializeSampleAllocator(NUM_ALLOCATOR_SAMPLES, type).ThrowOnError();
                ReportNegotiatedType(type);
            }

            queue.Object.QueueEventParamVar((uint)__MIDL___MIDL_itf_mfobjects_0000_0013_0001.MEStreamStarted, Guid.Empty, HRESULTS.S_OK, null).ThrowOnError();
            Interlocked.Exchange(ref _sampleFailureReported, 0);
            _state = _MF_STREAM_STATE.MF_STREAM_STATE_RUNNING;
            return HRESULTS.S_OK;
        }

        public HRESULT Stop()
        {
            var queue = _queue;
            var allocator = _allocator;
            if (queue == null || allocator == null)
            {
                return HRESULTS.MF_E_SHUTDOWN;
            }

            allocator.Object.UninitializeSampleAllocator();
            queue.Object.QueueEventParamVar((uint)__MIDL___MIDL_itf_mfobjects_0000_0013_0001.MEStreamStopped, Guid.Empty, HRESULTS.S_OK, null).ThrowOnError();
            _state = _MF_STREAM_STATE.MF_STREAM_STATE_STOPPED;
            return HRESULTS.S_OK;
        }

        public static MFSampleAllocatorUsage GetAllocatorUsage() => MFSampleAllocatorUsage.MFSampleAllocatorUsage_UsesProvidedAllocator;

        public HRESULT SetAllocator(object allocator)
        {
            if (allocator is not IMFVideoSampleAllocatorEx aex)
            {
                return allocator == null ? HRESULTS.E_POINTER : HRESULTS.E_NOINTERFACE;
            }

            _allocator = new ComObject<IMFVideoSampleAllocatorEx>(aex);
            return HRESULTS.S_OK;
        }

        // 保持 CPU 样本分配：忽略 D3D 管理器，避免 GPU 纹理样本无法直接写入。
        public HRESULT Set3DManager(object? manager) => HRESULTS.S_OK;

        public HRESULT GetEvent(uint flags, out IMFMediaEvent evt)
        {
            lock (_lock)
            {
                var queue = _queue;
                if (queue == null)
                {
                    evt = null!;
                    return HRESULTS.MF_E_SHUTDOWN;
                }

                return queue.Object.GetEvent(flags, out evt);
            }
        }

        public HRESULT BeginGetEvent(IMFAsyncCallback callback, object state)
        {
            lock (_lock)
            {
                var queue = _queue;
                if (queue == null)
                {
                    return HRESULTS.MF_E_SHUTDOWN;
                }

                return queue.Object.BeginGetEvent(callback, state);
            }
        }

        public HRESULT EndGetEvent(IMFAsyncResult result, out IMFMediaEvent evt)
        {
            lock (_lock)
            {
                var queue = _queue;
                if (queue == null)
                {
                    evt = null!;
                    return HRESULTS.MF_E_SHUTDOWN;
                }

                return queue.Object.EndGetEvent(result, out evt);
            }
        }

        public HRESULT QueueEvent(uint type, Guid extendedType, HRESULT hrStatus, PROPVARIANT value)
        {
            lock (_lock)
            {
                var queue = _queue;
                return queue == null ? HRESULTS.MF_E_SHUTDOWN : queue.Object.QueueEventParamVar(type, extendedType, hrStatus, value);
            }
        }

        public HRESULT GetMediaSource(out IMFMediaSource mediaSource)
        {
            lock (_lock)
            {
                mediaSource = _source;
                return HRESULTS.S_OK;
            }
        }

        public HRESULT GetStreamDescriptor(out IMFStreamDescriptor streamDescriptor)
        {
            lock (_lock)
            {
                var descriptor = _descriptor;
                if (descriptor == null)
                {
                    streamDescriptor = null!;
                    return HRESULTS.MF_E_SHUTDOWN;
                }

                streamDescriptor = descriptor.Object;
                return HRESULTS.S_OK;
            }
        }

        public HRESULT RequestSample(object token)
        {
            try
            {
                lock (_lock)
                {
                    var queue = _queue;
                    var allocator = _allocator;
                    if (allocator == null || queue == null)
                    {
                        return HRESULTS.MF_E_SHUTDOWN;
                    }

                    allocator.Object.AllocateSample(out var sample).ThrowOnError();
                    using (var inputSample = new ComObject<IMFSample>(sample))
                    {
                        sample.SetSampleTime(Functions.MFGetSystemTime()).ThrowOnError();
                        sample.SetSampleDuration(333333).ThrowOnError();
                        _reader.ReadLatest();
                        using (var buffer = sample.GetBufferByIndex(0))
                        {
                            buffer.WithLock((scanline, length, _) =>
                            {
                                if (length < SharedFrameReader.FrameBytes)
                                {
                                    throw new InvalidOperationException("样本缓冲区过小");
                                }

                                Marshal.Copy(_reader.CurrentFrame, 0, scanline, SharedFrameReader.FrameBytes);
                            });
                            buffer.Object.SetCurrentLength((uint)SharedFrameReader.FrameBytes).ThrowOnError();
                        }

                        if (token != null)
                        {
                            sample.SetUnknown(MFConstants.MFSampleExtension_Token, token).ThrowOnError();
                        }

                        queue.Object.QueueEventParamUnk((uint)__MIDL___MIDL_itf_mfobjects_0000_0013_0001.MEMediaSample, Guid.Empty, HRESULTS.S_OK, sample).ThrowOnError();
                    }

                    // 与上游 VCamNetSample 一致：定期回收已排队样本的 RCW，否则分配器会过早占满。
                    if (++_sampleCount % (NUM_ALLOCATOR_SAMPLES / 2) == 0)
                    {
                        GC.Collect();
                    }

                    return HRESULTS.S_OK;
                }
            }
            catch (Exception ex)
            {
                if (Interlocked.Exchange(ref _sampleFailureReported, 1) == 0)
                {
                    ReportDiagnostic($"SampleFailed 0x{ex.HResult:X8}");
                }
                return HRESULTS.E_FAIL;
            }
        }

        private static void ReportNegotiatedType(IMFMediaType type)
        {
            try
            {
                if (type.GetGUID(MFConstants.MF_MT_SUBTYPE, out var subtype).IsSuccess &&
                    type.GetUINT64(MFConstants.MF_MT_FRAME_SIZE, out var size).IsSuccess &&
                    type.GetUINT64(MFConstants.MF_MT_FRAME_RATE, out var rate).IsSuccess)
                {
                    ReportDiagnostic($"NegotiatedType {subtype:B} {size >> 32}x{(uint)size} {rate >> 32}/{(uint)rate}");
                }
            }
            catch (Exception) { }
        }

        private static void ReportDiagnostic(string message)
        {
            try { EventProvider.LogInfo(message); }
            catch (Exception) { }
        }

        public HRESULT SetStreamState(_MF_STREAM_STATE value)
        {
            if (_state != value)
            {
                switch (value)
                {
                    case _MF_STREAM_STATE.MF_STREAM_STATE_STOPPED:
                        return Stop();
                    case _MF_STREAM_STATE.MF_STREAM_STATE_PAUSED:
                        if (_state != _MF_STREAM_STATE.MF_STREAM_STATE_RUNNING)
                        {
                            return HRESULTS.MF_E_INVALID_STATE_TRANSITION;
                        }

                        _state = value;
                        break;
                    case _MF_STREAM_STATE.MF_STREAM_STATE_RUNNING:
                        return Start(null);
                    default:
                        return HRESULTS.MF_E_INVALID_STATE_TRANSITION;
                }
            }

            return HRESULTS.S_OK;
        }

        public HRESULT GetStreamState(out _MF_STREAM_STATE value)
        {
            value = _state;
            return HRESULTS.S_OK;
        }

        public HRESULT KsProperty(ref KSIDENTIFIER property, uint propertyLength, nint propertyData, uint dataLength, out uint bytesReturned)
        {
            bytesReturned = 0;
            return HRESULT.FromWin32(Utilities.Constants.ERROR_SET_NOT_FOUND);
        }

        public HRESULT KsMethod(ref KSIDENTIFIER method, uint methodLength, nint methodData, uint dataLength, out uint bytesReturned)
        {
            bytesReturned = 0;
            return HRESULT.FromWin32(Utilities.Constants.ERROR_SET_NOT_FOUND);
        }

        public HRESULT KsEvent(ref KSIDENTIFIER evt, uint eventLength, nint eventData, uint dataLength, out uint bytesReturned)
        {
            bytesReturned = 0;
            return HRESULT.FromWin32(Utilities.Constants.ERROR_SET_NOT_FOUND);
        }

        protected override void Dispose(bool disposing)
        {
            Interlocked.Exchange(ref _descriptor!, null)?.Dispose();
            Interlocked.Exchange(ref _queue!, null)?.Dispose();
            Interlocked.Exchange(ref _allocator!, null)?.Dispose();
            _reader.Dispose();
            base.Dispose(disposing);
        }
    }
}
