using System;
using System.IO;
using System.IO.MemoryMappedFiles;
using DroidBridge.VcamSource.Utilities;

namespace DroidBridge.VcamSource
{
    /// <summary>读取 DroidBridge 写入的固定 1280×720 NV12 最新帧（文件映射 + 序列锁）。</summary>
    internal sealed class SharedFrameReader : IDisposable
    {
        public const int Width = 1280;
        public const int Height = 720;
        public const int FrameBytes = Width * Height * 3 / 2;
        public const int HeaderBytes = 64;
        public const string Magic = "DCV1";
        private static readonly string FilePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "DroidBridge", "vcam-frame.bin");

        private readonly byte[] _frame = new byte[FrameBytes];
        private MemoryMappedFile? _map;
        private MemoryMappedViewAccessor? _view;
        private DateTime _lastOpenAttempt = DateTime.MinValue;
        private string? _reportedState;

        public byte[] CurrentFrame => _frame;

        public void ReadLatest()
        {
            EnsureOpen();
            var view = _view;
            if (view == null)
            {
                FillBlack();
                return;
            }

            try
            {
                var seq1 = view.ReadInt64(16);
                if (seq1 > 0 && (seq1 & 1) == 0)
                {
                    view.ReadArray(HeaderBytes, _frame, 0, FrameBytes);
                    var seq2 = view.ReadInt64(16);
                    if (seq1 == seq2 && (seq2 & 1) == 0)
                    {
                        ReportState("FrameReady");
                        return;
                    }
                }
            }
            catch (Exception ex)
            {
                ReportState("ReadFailed", ex.HResult);
                CloseMapping();
            }

            FillBlack();
        }

        private void EnsureOpen()
        {
            if (_view != null)
            {
                return;
            }

            if ((DateTime.UtcNow - _lastOpenAttempt).TotalMilliseconds < 500)
            {
                return;
            }

            _lastOpenAttempt = DateTime.UtcNow;
            FileStream? stream = null;
            try
            {
                stream = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                if (stream.Length < HeaderBytes + FrameBytes)
                {
                    ReportState("InvalidHeader");
                    return;
                }

                _map = MemoryMappedFile.CreateFromFile(stream, null, 0, MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: false);
                stream = null;
                _view = _map.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
                var magic = new byte[4];
                _view.ReadArray(0, magic, 0, 4);
                if (!magic.AsSpan().SequenceEqual("DCV1"u8) ||
                    _view.ReadInt32(4) != Width || _view.ReadInt32(8) != Height || _view.ReadInt32(12) != Width)
                {
                    ReportState("InvalidHeader");
                    CloseMapping();
                }
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                ReportState("FileMissing");
                CloseMapping();
            }
            catch (UnauthorizedAccessException ex)
            {
                ReportState("AccessDenied", ex.HResult);
                CloseMapping();
            }
            catch (Exception ex)
            {
                ReportState("OpenFailed", ex.HResult);
                CloseMapping();
            }
            finally
            {
                stream?.Dispose();
            }
        }

        private void ReportState(string state, int? hresult = null)
        {
            if (_reportedState == state)
            {
                return;
            }

            _reportedState = state;
            try
            {
                EventProvider.LogInfo(hresult is null ? state : $"{state} 0x{hresult:X8}");
            }
            catch (Exception)
            {
                // Diagnostic logging must not interrupt a media sample.
            }
        }

        private void CloseMapping()
        {
            try { _view?.Dispose(); } catch (Exception) { }
            try { _map?.Dispose(); } catch (Exception) { }
            _view = null;
            _map = null;
        }

        private void FillBlack()
        {
            for (var i = 0; i < Width * Height; i++) _frame[i] = 16;
            for (var i = Width * Height; i < FrameBytes; i++) _frame[i] = 128;
        }

        public void Dispose() => CloseMapping();
    }
}
