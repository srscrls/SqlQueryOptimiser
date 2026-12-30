using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using SqlQueryOptimiser.Core;

namespace SqlQueryOptimiser.Infrastructure;

// Each slot owns a page-aligned buffer and an OVERLAPPED structure until its completion is dequeued.
internal sealed unsafe class UnbufferedReadSession : IDisposable
{
    private const int Page = 8192, MaxDepth = 32, MaxBlock = 65536, Alignment = 4096;
    private const uint NoBuffering = 0x20000000, Overlapped = 0x40000000, DeleteOnClose = 0x04000000;
    private const int Pending = 997;
    [StructLayout(LayoutKind.Sequential)]
    private struct Request
    {
        public nuint Status, Information;
        public uint Offset, OffsetHigh;
        public nint EventHandle;
    }
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint security, uint create, uint flags, nint template);
    [DllImport("kernel32.dll", SetLastError=true)]
    private static extern nint CreateIoCompletionPort(SafeFileHandle file, nint port, nuint key, uint concurrency);
    [DllImport("kernel32.dll", SetLastError=true)]
    private static extern int ReadFile(SafeFileHandle file, byte* dest, uint count, uint* result, Request* request);
    [DllImport("kernel32.dll", SetLastError=true)]
    private static extern int WriteFile(SafeFileHandle file, byte* source, uint count, uint* result, Request* request);
    [DllImport("kernel32.dll", SetLastError=true)]
    private static extern int GetQueuedCompletionStatus(nint port, out uint bytes, out nuint key, out Request* completed, uint timeout);
    [DllImport("kernel32.dll", SetLastError=true)]
    private static extern int FlushFileBuffers(SafeFileHandle file);
    [DllImport("kernel32.dll")] private static extern int CloseHandle(nint handle);

    [DllImport("kernel32.dll", SetLastError=true)]
    private static extern int CancelIoEx(SafeFileHandle file, Request* request);

    private readonly SafeFileHandle file;
    private readonly nint port;
    private readonly byte* memory;
    private readonly Request* requests;
    private int pending;
    private bool disposed;

    public UnbufferedReadSession(CalibrationTarget target, int length, CancellationToken token)
    {
        if (length <= 0 || length % MaxBlock != 0) throw new ArgumentOutOfRangeException(nameof(length));
        WindowsVolume.RequireSpace(target.Folder, length);
        var path = Path.Combine(target.Folder, $"SqlQueryOptimiser-{Guid.NewGuid():N}.tmp");
        file = CreateFileW(path, 0xC0000000, 0, 0, 1, NoBuffering | Overlapped | DeleteOnClose, 0);
        if (file.IsInvalid) throw new Win32Exception();
        try
        {
            if (WindowsVolume.Identify(file) != target.Key.VolumeId)
                throw new IOException("Volume changed. Select the folder again.");
            port = CreateIoCompletionPort(file, 0, 0, 1);
            if (port == 0) throw new Win32Exception();
            memory = (byte*)NativeMemory.AlignedAlloc(MaxBlock * MaxDepth, Alignment);
            requests = (Request*)NativeMemory.AllocZeroed(MaxDepth, (nuint)sizeof(Request));
            Fill(length, token);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private void Check(int result)
    {
        if (result == 0 && Marshal.GetLastWin32Error() != Pending) throw new Win32Exception();
        pending++;
    }

    private int Complete(int block)
    {
        int success = GetQueuedCompletionStatus(port, out uint bytes, out _, out Request* request, 60000);
        if (request != null) pending--;
        if (success == 0) throw new Win32Exception();
        int slot = (int)(request - requests);
        if (bytes != block || (uint)slot >= MaxDepth) throw new IOException("Short or unexpected completion.");
        return slot;
    }

    private void Fill(int length, CancellationToken token)
    {
        // Every 8 KiB page contains a unique marker and incompressible padding.
        for (int offset = 0; offset < length; offset += MaxBlock)
        {
            token.ThrowIfCancellationRequested();
            RandomNumberGenerator.Fill(new Span<byte>(memory, MaxBlock));
            for (int i = 0; i < MaxBlock; i += Page) *(int*)(memory + i) = offset + i;
            *requests = new Request { Offset = (uint)offset };
            Check(WriteFile(file, memory, MaxBlock, null, requests));
            Complete(MaxBlock);
        }
        if (FlushFileBuffers(file) == 0) throw new Win32Exception();
    }

    private void Submit(int slot, int block, int index)
    {
        requests[slot] = new Request { Offset = checked((uint)(block * index)) };
        Check(ReadFile(file, memory + MaxBlock * slot, (uint)block, null, requests + slot));
    }

    public double Pass(int block, int depth, int[] order, int count, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (block is not (Page or MaxBlock)) throw new ArgumentOutOfRangeException(nameof(block));
        if (depth is < 1 or > MaxDepth) throw new ArgumentOutOfRangeException(nameof(depth));
        if (count < depth || count > order.Length) throw new ArgumentOutOfRangeException(nameof(count));
        token.ThrowIfCancellationRequested();
        var start = Stopwatch.GetTimestamp();
        for (int i = 0; i < depth; i++) Submit(i, block, order[i]);
        int next = depth;
        for (int i = 0; i < count; i++)
        {
            token.ThrowIfCancellationRequested();
            int slot = Complete(block);
            int offset = (int)requests[slot].Offset;
            byte* data = memory + slot * MaxBlock;
            for (int p = 0; p < block; p += Page)
                if (*(int*)(data + p) != offset + p) throw new IOException("Page marker mismatch.");
            if (next < count) Submit(slot, block, order[next++]);
        }
        return Stopwatch.GetElapsedTime(start).TotalSeconds;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (pending > 0)
        {
            CancelIoEx(file, null);
            // CancelIoEx only requests cancellation. Drain successful and cancelled I/O before freeing memory.
            while (pending > 0)
            {
                GetQueuedCompletionStatus(port, out _, out _, out Request* request, uint.MaxValue);
                if (request != null) pending--;
            }
        }
        file.Dispose();
        if (port != 0) CloseHandle(port);
        NativeMemory.AlignedFree(memory);
        NativeMemory.Free(requests);
    }
}
