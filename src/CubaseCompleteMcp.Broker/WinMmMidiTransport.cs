using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using CubaseCompleteMcp.Core;
using Microsoft.Extensions.Logging;

namespace CubaseCompleteMcp.Broker;

public sealed class WinMmMidiTransport : IAsyncDisposable
{
    private const uint CallbackFunction = 0x00030000;
    private const uint MimLongData = 0x3C4;
    private const uint MomDone = 0x3C9;
    private const int InputBufferBytes = 64 * 1024;
    private const int InputBufferCount = 8;

    private readonly ILogger<WinMmMidiTransport> _logger;
    private readonly MidiInProc _inputCallback;
    private readonly MidiOutProc _outputCallback;
    private readonly ConcurrentDictionary<IntPtr, TaskCompletionSource<bool>> _outputCompletions = new();
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly object _lifecycleGate = new();
    private readonly object _inputIoGate = new();
    private readonly List<InputBufferSlot> _inputBuffers = [];

    private Channel<InputPacket>? _inputChannel;
    private Task? _inputWorker;
    private IntPtr _inputHandle;
    private IntPtr _outputHandle;
    private volatile bool _isOpen;
    private volatile bool _closing;
    private volatile bool _disposing;
    private volatile bool _disposed;
    private Task? _disposeTask;

    public WinMmMidiTransport(ILogger<WinMmMidiTransport> logger)
    {
        _logger = logger;
        _inputCallback = OnMidiInput;
        _outputCallback = OnMidiOutput;
    }

    public event EventHandler<byte[]>? MessageReceived;
    public bool IsOpen => _isOpen && !_closing && !_disposing && !_disposed;
    public string? LastError { get; private set; }

    public IReadOnlyList<MidiPortSnapshot> EnumeratePorts()
    {
        var ports = new List<MidiPortSnapshot>();
        for (uint index = 0; index < midiInGetNumDevs(); index++)
        {
            if (midiInGetDevCapsW((UIntPtr)index, out var caps, (uint)Marshal.SizeOf<MidiInCaps>()) == 0)
            {
                ports.Add(new MidiPortSnapshot(index, caps.Name, true));
            }
        }

        for (uint index = 0; index < midiOutGetNumDevs(); index++)
        {
            if (midiOutGetDevCapsW((UIntPtr)index, out var caps, (uint)Marshal.SizeOf<MidiOutCaps>()) == 0)
            {
                ports.Add(new MidiPortSnapshot(index, caps.Name, false));
            }
        }

        return ports;
    }

    public bool TryOpen(string inputPortName, string outputPortName)
    {
        lock (_lifecycleGate)
        {
            ThrowIfDisposed();
            if (_inputHandle != IntPtr.Zero && _outputHandle != IntPtr.Zero && !_closing)
            {
                return true;
            }

            LastError = null;
            var ports = EnumeratePorts();
            var input = ports.SingleOrDefault(port => port.IsInput && port.Name.Equals(inputPortName, StringComparison.OrdinalIgnoreCase));
            var output = ports.SingleOrDefault(port => !port.IsInput && port.Name.Equals(outputPortName, StringComparison.OrdinalIgnoreCase));
            if (input is null || output is null)
            {
                LastError = $"Required loopMIDI ports were not found. Input='{inputPortName}', output='{outputPortName}'.";
                return false;
            }

            try
            {
                _closing = false;
                var channel = Channel.CreateUnbounded<InputPacket>(new UnboundedChannelOptions
                {
                    SingleReader = true,
                    SingleWriter = false
                });
                _inputChannel = channel;
                Check(midiInOpen(out _inputHandle, input.Id, _inputCallback, IntPtr.Zero, CallbackFunction), "midiInOpen");
                Check(midiOutOpen(out _outputHandle, output.Id, _outputCallback, IntPtr.Zero, CallbackFunction), "midiOutOpen");
                PrepareInputBuffers();
                _inputWorker = Task.Run(() => ProcessInputLoopAsync(channel.Reader));
                Check(midiInStart(_inputHandle), "midiInStart");
                _isOpen = true;
                return true;
            }
            catch (Exception error)
            {
                LastError = error.Message;
                _logger.LogWarning(error, "Could not open Cubase MIDI ports.");
                CloseHandlesLocked();
                return false;
            }
        }
    }

    public async Task SendAsync(ReadOnlyMemory<byte> message, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (!IsOpen)
        {
            throw new InvalidOperationException("MIDI transport is not open.");
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token);
        try
        {
            await _sendGate.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_disposeCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new ObjectDisposedException(nameof(WinMmMidiTransport));
        }
        catch (ObjectDisposedException)
        {
            throw new ObjectDisposedException(nameof(WinMmMidiTransport));
        }

        IntPtr data = IntPtr.Zero;
        IntPtr headerPointer = IntPtr.Zero;
        IntPtr outputHandle;
        var prepared = false;
        var headerReleasedByDriver = true;
        try
        {
            lock (_lifecycleGate)
            {
                ThrowIfDisposed();
                if (_closing || _outputHandle == IntPtr.Zero)
                    throw new InvalidOperationException("MIDI transport is not open.");
                outputHandle = _outputHandle;
            }

            data = Marshal.AllocHGlobal(message.Length);
            Marshal.Copy(message.ToArray(), 0, data, message.Length);
            var header = CreateHeader(data, message.Length);
            headerPointer = Marshal.AllocHGlobal(Marshal.SizeOf<MidiHeader>());
            Marshal.StructureToPtr(header, headerPointer, false);
            Check(midiOutPrepareHeader(outputHandle, headerPointer, (uint)Marshal.SizeOf<MidiHeader>()), "midiOutPrepareHeader");
            prepared = true;

            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _outputCompletions[headerPointer] = completion;
            headerReleasedByDriver = false;
            Check(midiOutLongMsg(outputHandle, headerPointer, (uint)Marshal.SizeOf<MidiHeader>()), "midiOutLongMsg");
            await completion.Task.WaitAsync(TimeSpan.FromSeconds(5), linked.Token).ConfigureAwait(false);
            Check(midiOutUnprepareHeader(outputHandle, headerPointer, (uint)Marshal.SizeOf<MidiHeader>()), "midiOutUnprepareHeader");
            prepared = false;
            headerReleasedByDriver = true;
        }
        catch (Exception error)
        {
            IntPtr currentOutput;
            lock (_lifecycleGate) currentOutput = _outputHandle;
            if (currentOutput != IntPtr.Zero)
            {
                _ = midiOutReset(currentOutput);
                if (headerPointer != IntPtr.Zero && _outputCompletions.TryGetValue(headerPointer, out var pending))
                {
                    try { await pending.Task.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false); }
                    catch (TimeoutException) { }
                }
                if (prepared && headerPointer != IntPtr.Zero)
                {
                    var unprepare = midiOutUnprepareHeader(currentOutput, headerPointer, (uint)Marshal.SizeOf<MidiHeader>());
                    headerReleasedByDriver = unprepare == 0;
                    if (headerReleasedByDriver) prepared = false;
                }
            }

            if (error is OperationCanceledException && _disposeCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw new ObjectDisposedException(nameof(WinMmMidiTransport));
            }

            throw;
        }
        finally
        {
            if (headerPointer != IntPtr.Zero)
            {
                _outputCompletions.TryRemove(headerPointer, out _);
                if (!prepared || headerReleasedByDriver)
                    Marshal.FreeHGlobal(headerPointer);
            }

            if (data != IntPtr.Zero && (!prepared || headerReleasedByDriver))
            {
                Marshal.FreeHGlobal(data);
            }

            try { _sendGate.Release(); }
            catch (ObjectDisposedException) { }
        }
    }

    private void PrepareInputBuffers()
    {
        var headerSize = (uint)Marshal.SizeOf<MidiHeader>();
        for (var i = 0; i < InputBufferCount; i++)
        {
            var buffer = Marshal.AllocHGlobal(InputBufferBytes);
            var headerPointer = IntPtr.Zero;
            try
            {
                var header = CreateHeader(buffer, InputBufferBytes);
                headerPointer = Marshal.AllocHGlobal((int)headerSize);
                Marshal.StructureToPtr(header, headerPointer, false);
                var slot = new InputBufferSlot(headerPointer, buffer);
                _inputBuffers.Add(slot);
                Check(midiInPrepareHeader(_inputHandle, headerPointer, headerSize), "midiInPrepareHeader");
                slot.Prepared = true;
                Check(midiInAddBuffer(_inputHandle, headerPointer, headerSize), "midiInAddBuffer");
            }
            catch
            {
                if (headerPointer == IntPtr.Zero && buffer != IntPtr.Zero)
                    Marshal.FreeHGlobal(buffer);
                throw;
            }
        }
    }

    /// <summary>
    /// WinMM MidiInProc callback. Never calls WinMM APIs or runs user handlers here: it copies the SysEx bytes
    /// and posts the buffer back to the worker loop for safe re-queuing and dispatch.
    /// </summary>
    private void OnMidiInput(IntPtr handle, uint message, IntPtr instance, IntPtr parameter1, IntPtr parameter2)
    {
        if (message != MimLongData || parameter1 == IntPtr.Zero || _closing || _disposed)
        {
            return;
        }

        try
        {
            var header = Marshal.PtrToStructure<MidiHeader>(parameter1);
            byte[]? data = null;
            if (header.BytesRecorded > 0 && header.BytesRecorded <= header.BufferLength)
            {
                data = new byte[header.BytesRecorded];
                Marshal.Copy(header.Data, data, 0, data.Length);
            }

            _inputChannel?.Writer.TryWrite(new InputPacket(handle, parameter1, data));
        }
        catch (Exception error)
        {
            _logger.LogError(error, "Failed to capture incoming Cubase SysEx.");
        }
    }

    private async Task ProcessInputLoopAsync(ChannelReader<InputPacket> reader)
    {
        var headerSize = (uint)Marshal.SizeOf<MidiHeader>();
        await foreach (var packet in reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                // Re-queue the buffer before invoking listeners so WinMM always has buffers ready for bursts.
                lock (_inputIoGate)
                {
                    if (!_closing && !_disposed && _inputHandle == packet.Handle && packet.Handle != IntPtr.Zero)
                    {
                        var header = Marshal.PtrToStructure<MidiHeader>(packet.Header);
                        header.BytesRecorded = 0;
                        Marshal.StructureToPtr(header, packet.Header, false);
                        _ = midiInAddBuffer(packet.Handle, packet.Header, headerSize);
                    }
                }

                if (!_closing && !_disposed && packet.Data is { Length: > 0 })
                {
                    MessageReceived?.Invoke(this, packet.Data);
                }
            }
            catch (Exception error)
            {
                _logger.LogError(error, "Failed to process incoming Cubase SysEx.");
            }
        }
    }

    private void OnMidiOutput(IntPtr handle, uint message, IntPtr instance, IntPtr parameter1, IntPtr parameter2)
    {
        if (message == MomDone && parameter1 != IntPtr.Zero && _outputCompletions.TryGetValue(parameter1, out var completion))
        {
            completion.TrySetResult(true);
        }
    }

    private static MidiHeader CreateHeader(IntPtr data, int length) => new()
    {
        Data = data,
        BufferLength = checked((uint)length),
        BytesRecorded = 0,
        Reserved = new IntPtr[8]
    };

    private static void Check(uint result, string operation)
    {
        if (result != 0)
        {
            throw new Win32Exception((int)result, $"{operation} failed with MMRESULT {result}.");
        }
    }

    private void CloseHandlesLocked()
    {
        _closing = true;
        _isOpen = false;
        IntPtr inputHandle;
        lock (_inputIoGate)
        {
            inputHandle = _inputHandle;
            _inputHandle = IntPtr.Zero;
        }
        var outputHandle = _outputHandle;
        var channel = _inputChannel;
        var worker = _inputWorker;
        _outputHandle = IntPtr.Zero;
        _inputChannel = null;
        _inputWorker = null;

        channel?.Writer.TryComplete();

        var headerSize = (uint)Marshal.SizeOf<MidiHeader>();
        if (inputHandle != IntPtr.Zero)
        {
            _ = midiInStop(inputHandle);
            _ = midiInReset(inputHandle);
        }

        var workerExited = true;
        if (worker is not null)
        {
            try { workerExited = worker.Wait(TimeSpan.FromMilliseconds(500)); }
            catch (AggregateException) { workerExited = true; }
        }

        foreach (var slot in _inputBuffers)
        {
            var canFree = workerExited && !slot.Prepared;
            if (slot.Prepared && inputHandle != IntPtr.Zero)
            {
                var unprepare = midiInUnprepareHeader(inputHandle, slot.Header, headerSize);
                canFree = workerExited && unprepare == 0;
            }
            if (canFree)
            {
                if (slot.Header != IntPtr.Zero) Marshal.FreeHGlobal(slot.Header);
                if (slot.Buffer != IntPtr.Zero) Marshal.FreeHGlobal(slot.Buffer);
            }
        }
        _inputBuffers.Clear();

        if (inputHandle != IntPtr.Zero)
        {
            _ = midiInClose(inputHandle);
        }

        if (outputHandle != IntPtr.Zero)
        {
            _ = midiOutReset(outputHandle);
            _ = midiOutClose(outputHandle);
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed || _disposing, this);

    public ValueTask DisposeAsync()
    {
        lock (_lifecycleGate)
        {
            if (_disposeTask is not null) return new ValueTask(_disposeTask);
            _disposing = true;
            _closing = true;
            _isOpen = false;
        }
        // Cancel queued and in-flight SendAsync waiters outside _lifecycleGate before tearing down handles and _sendGate.
        _disposeCts.Cancel();
        Task disposeTask;
        lock (_lifecycleGate)
        {
            disposeTask = _disposeTask ??= DisposeCoreAsync();
        }
        return new ValueTask(disposeTask);
    }

    private async Task DisposeCoreAsync()
    {
        // Wait for any in-flight SendAsync to exit before tearing down the output handle and disposing the gate.
        var acquiredSendGate = false;
        try
        {
            acquiredSendGate = await _sendGate.WaitAsync(TimeSpan.FromSeconds(6)).ConfigureAwait(false);
        }
        catch (ObjectDisposedException) { }

        lock (_lifecycleGate)
        {
            if (!_disposed)
            {
                _disposed = true;
                CloseHandlesLocked();
            }
        }

        // Dispose _sendGate directly without releasing it back to queued waiters first.
        if (acquiredSendGate)
        {
            _sendGate.Dispose();
        }
    }

    private readonly record struct InputPacket(IntPtr Handle, IntPtr Header, byte[]? Data);

    private sealed class InputBufferSlot(IntPtr header, IntPtr buffer)
    {
        public IntPtr Header { get; } = header;
        public IntPtr Buffer { get; } = buffer;
        public bool Prepared { get; set; }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MidiInCaps
    {
        public ushort ManufacturerId;
        public ushort ProductId;
        public uint DriverVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name;
        public uint Support;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MidiOutCaps
    {
        public ushort ManufacturerId;
        public ushort ProductId;
        public uint DriverVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name;
        public ushort Technology;
        public ushort Voices;
        public ushort Notes;
        public ushort ChannelMask;
        public uint Support;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MidiHeader
    {
        public IntPtr Data;
        public uint BufferLength;
        public uint BytesRecorded;
        public IntPtr User;
        public uint Flags;
        public IntPtr Next;
        public IntPtr ReservedPointer;
        public uint Offset;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)] public IntPtr[] Reserved;
    }

    private delegate void MidiInProc(IntPtr handle, uint message, IntPtr instance, IntPtr parameter1, IntPtr parameter2);
    private delegate void MidiOutProc(IntPtr handle, uint message, IntPtr instance, IntPtr parameter1, IntPtr parameter2);

    [DllImport("winmm.dll")]
    private static extern uint midiInGetNumDevs();
    [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
    private static extern uint midiInGetDevCapsW(UIntPtr deviceId, out MidiInCaps caps, uint size);
    [DllImport("winmm.dll")]
    private static extern uint midiOutGetNumDevs();
    [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
    private static extern uint midiOutGetDevCapsW(UIntPtr deviceId, out MidiOutCaps caps, uint size);
    [DllImport("winmm.dll")]
    private static extern uint midiInOpen(out IntPtr handle, uint deviceId, MidiInProc callback, IntPtr instance, uint flags);
    [DllImport("winmm.dll")]
    private static extern uint midiInPrepareHeader(IntPtr handle, IntPtr header, uint size);
    [DllImport("winmm.dll")]
    private static extern uint midiInUnprepareHeader(IntPtr handle, IntPtr header, uint size);
    [DllImport("winmm.dll")]
    private static extern uint midiInAddBuffer(IntPtr handle, IntPtr header, uint size);
    [DllImport("winmm.dll")]
    private static extern uint midiInStart(IntPtr handle);
    [DllImport("winmm.dll")]
    private static extern uint midiInStop(IntPtr handle);
    [DllImport("winmm.dll")]
    private static extern uint midiInReset(IntPtr handle);
    [DllImport("winmm.dll")]
    private static extern uint midiInClose(IntPtr handle);
    [DllImport("winmm.dll")]
    private static extern uint midiOutOpen(out IntPtr handle, uint deviceId, MidiOutProc callback, IntPtr instance, uint flags);
    [DllImport("winmm.dll")]
    private static extern uint midiOutPrepareHeader(IntPtr handle, IntPtr header, uint size);
    [DllImport("winmm.dll")]
    private static extern uint midiOutUnprepareHeader(IntPtr handle, IntPtr header, uint size);
    [DllImport("winmm.dll")]
    private static extern uint midiOutLongMsg(IntPtr handle, IntPtr header, uint size);
    [DllImport("winmm.dll")]
    private static extern uint midiOutReset(IntPtr handle);
    [DllImport("winmm.dll")]
    private static extern uint midiOutClose(IntPtr handle);
}
