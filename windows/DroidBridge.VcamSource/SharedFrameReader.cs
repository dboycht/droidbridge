using System;
using System.IO;
using System.IO.MemoryMappedFiles;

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
                        return;
                    }
                }
            }
            catch (Exception)
            {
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
            try
            {
                if (!File.Exists(FilePath))
                {
                    return;
                }

                var stream = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                _map = MemoryMappedFile.CreateFromFile(stream, null, 0, MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: false);
                _view = _map.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
                var magic = new byte[4];
                _view.ReadArray(0, magic, 0, 4);
                if (magic[0] != (byte)'D' || magic[1] != (byte)'C' || magic[2] != (byte)'V' || magic[3] != (byte)'1')
                {
                    CloseMapping();
                }
            }
            catch (Exception)
            {
                CloseMapping();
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
