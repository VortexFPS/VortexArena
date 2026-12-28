using System;
using System.Collections.Generic;
using System.IO;
using VortexArena.Net.Demo;
using VortexArena.Net.Relay;
using Xunit;
using static VortexArena.Tests.Relay.RelayTestKit;

namespace VortexArena.Tests.Relay;

public partial class RelayUplinkTests
{
    private sealed class FaultStream : MemoryStream
    {
        public bool FailWrites;
        public bool FailFlush;
        public bool FailClose;
        public int FailedWrites;
        public int Disposals;
        public readonly IOException WriteError = new("out of space");
        public readonly IOException FlushError = new("flush failed");
        public readonly IOException CloseError = new("close failed");

        // Leave the frame type byte on disk; fail in the middle of the frame header.
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (FailWrites)
            {
                FailedWrites++;
                throw WriteError;
            }
            base.Write(buffer);
        }

        public override void Flush()
        {
            if (FailFlush)
                throw FlushError;
            base.Flush();
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                Disposals++;
                if (FailClose)
                    throw CloseError;
            }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RecordingFault_FanOut_Still_Delivers_The_Failed_Tap_And_Following_Frames(bool failOnEvent)
    {
        var disk = new FaultStream { FailClose = true };
        var failed = new DemoRecorder(disk, Header());
        var reports = new List<Exception>();
        failed.Faulted += reports.Add;
        using var saved = new MemoryStream();
        using var healthy = new DemoRecorder(saved, Header(), leaveOpen: true);
        IDemoSink both = DemoSinkFanOut.Combine(failed, healthy)!;
        both.RecordTick(TimeAt(0), SceneAt(0, 10));
        disk.FailWrites = true;
        if (failOnEvent)
            both.RecordEventPacket(EventAt(0), reliable: true);
        both.RecordTick(TimeAt(1), SceneAt(1, 10));
        Assert.False(failed.Recording);
        Assert.Equal(1, disk.Disposals);
        both.RecordTick(TimeAt(2), SceneAt(2, 10));
        failed.Stop();
        failed.Dispose();
        healthy.Stop();

        Assert.Same(disk.WriteError, failed.Fault);
        Assert.Same(disk.WriteError, Assert.Single(reports));
        Assert.Equal(1u, failed.FrameCount);
        Assert.Equal(1, disk.FailedWrites); // no trailer on a torn frame
        Assert.Equal(1, disk.Disposals);
        saved.Position = 0;
        using var playback = new DemoPlayback(saved, leaveOpen: true);
        Assert.Equal(failOnEvent ? 4u : 3u, playback.Header.FrameCount);
        Assert.True(playback.Seek(100));
        AssertSameSet(SceneAt(2, 10), Sample(playback));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void RecordingFault_Stop_Reports_Flush_Or_Close_Once_And_Respects_Ownership(bool leaveOpen, bool failClose)
    {
        var disk = new FaultStream();
        var recorder = new DemoRecorder(disk, Header(), leaveOpen: leaveOpen);
        var reports = new List<Exception>();
        recorder.Faulted += reports.Add;
        recorder.RecordTick(TimeAt(0), SceneAt(0, 10));
        disk.FailFlush = !failClose;
        disk.FailClose = failClose;
        recorder.Stop();
        recorder.Dispose();
        Assert.False(recorder.Recording);
        Assert.Same(failClose ? disk.CloseError : disk.FlushError, recorder.Fault);
        Assert.Same(recorder.Fault, Assert.Single(reports));
        Assert.Equal(leaveOpen, disk.CanWrite);
        Assert.Equal(leaveOpen ? 0 : 1, disk.Disposals);
        if (leaveOpen)
            disk.Dispose();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RecordingFault_Relay_Still_Acks_Buffers_And_Ends_The_Stream(bool failOnFinish)
    {
        var rig = new Rig();
        var disk = new FaultStream();
        var reports = new List<Exception>();
        rig.Ingest.OpenRecorder = s =>
        {
            var recorder = new RelayRecorder(disk, s.Header);
            recorder.Faulted += reports.Add;
            return recorder;
        };
        RelayStream? ended = null;
        rig.Ingest.StreamEnded = s => ended = s;
        rig.Connect();
        rig.Frames(3);
        RelayStream stream = rig.Ingest.Stream!;
        RelayRecorder recording = stream.Recorder!;
        disk.FailWrites = !failOnFinish;
        disk.FailFlush = failOnFinish;
        rig.Frames(8);
        rig.Uplink.Pump(rig.Now);
        Assert.Equal(failOnFinish, recording.Recording);
        Assert.Equal(TimeAt(10), stream.Buffer.NewestServerTime);
        Assert.Equal(0u, rig.Uplink.InFlightBytes);
        Assert.Equal(RelayUplinkPhase.Streaming, rig.Uplink.Phase);
        rig.Uplink.Close("next map", rig.Now);
        rig.Ingest.StopRecording();
        Assert.Same(stream, ended);
        Assert.True(stream.Ended);
        Assert.False(recording.Recording);
        Assert.Same(failOnFinish ? disk.FlushError : disk.WriteError, recording.Fault);
        Assert.Same(recording.Fault, Assert.Single(reports));
        Assert.Equal(1, disk.Disposals);
    }

    [Fact]
    public void RecordingFault_Standalone_Writer_Releases_Stream_Even_When_Index_Write_Throws()
    {
        var disk = new FaultStream();
        var writer = new DemoFormat.Writer(disk, Header());
        disk.FailWrites = true;
        Assert.Same(disk.WriteError, Assert.Throws<IOException>(writer.Dispose));
        writer.Dispose();
        Assert.Equal(1, disk.Disposals);
    }
}
