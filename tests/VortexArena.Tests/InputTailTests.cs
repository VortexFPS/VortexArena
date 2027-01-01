using System;
using System.Collections.Generic;
using VortexArena.Net;
using Xunit;

namespace VortexArena.Tests;

/// <summary>Lost input datagrams must not lose input commands, at any frame rate.</summary>
public class InputTailTests
{
    [Theory]
    [InlineData(60)]
    [InlineData(144)]
    [InlineData(240)]
    [InlineData(500)]
    [InlineData(900)]
    public void TwoLostDatagramsInARow_LoseNoCommand(int fps)
    {
        // Every third datagram arrives, the two before it are lost.
        HashSet<uint> arrived = Run(fps, seconds: 3, packet => packet % 3 == 2, out uint newestArrived);
        for (uint seq = 1; seq <= newestArrived; seq++)
            Assert.Contains(seq, arrived);
    }

    [Fact]
    public void AHitchThatMakesManyCommandsAtOnce_SendsEarlyEnoughToRepeatThem()
    {
        var tail = new InputTail();
        int made = 0;
        for (int i = 0; i < 200; i++)
        {
            tail.Add();
            made++;
            if (!tail.Full)
                continue;
            int fresh = tail.Unsent;
            int carried = tail.Take();
            Assert.InRange(carried, fresh, InputTail.MaxCommands);
            if (made > fresh)
                Assert.True(carried >= 2 * fresh, $"{carried} commands cannot repeat the {fresh} of the datagram before");
        }
    }

    /// <summary>The send loop of ClientNet.SendInput at the default 72 datagrams per second.</summary>
    private static HashSet<uint> Run(int fps, int seconds, Func<int, bool> arrives, out uint newestArrived)
    {
        var buffer = new PredictionBuffer();
        var tail = new InputTail();
        var arrived = new HashSet<uint>();
        newestArrived = 0;
        double lastSend = 0;
        int packet = 0;
        for (int frame = 1; frame <= fps * seconds; frame++)
        {
            double now = frame / (double)fps;
            buffer.Push(new InputCommand { DeltaTime = 1f / fps, Buttons = (int)InputButtons.Attack });
            tail.Add();
            if (!tail.Full && now - lastSend < 1.0 / 72)
                continue;
            lastSend = now;
            int count = tail.Take();
            var w = new BitWriter();
            buffer.WriteRedundant(w, count);
            Assert.True(w.WrittenSpan.Length < 1300, $"{w.WrittenSpan.Length} bytes would be split");
            if (!arrives(packet++))
                continue;
            var r = new BitReader(w.WrittenSpan);
            for (int i = r.ReadByte(); i > 0; i--)
            {
                uint seq = InputCommand.Deserialize(ref r).Seq;
                arrived.Add(seq);
                newestArrived = Math.Max(newestArrived, seq);
            }
        }
        return arrived;
    }
}
