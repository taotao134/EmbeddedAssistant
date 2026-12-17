using System.Diagnostics;

namespace DeviceDebugStudio.Core.Transports;

public static class TransportPacketCoalescer
{
    public static int GetReadyPrefixCount(
        IReadOnlyList<TransportPacket> packets,
        DateTimeOffset now,
        TimeSpan maximumGap)
    {
        return GetReadyPrefixCount(packets, now, 0, maximumGap);
    }

    public static int GetReadyPrefixCount(
        IReadOnlyList<TransportPacket> packets,
        DateTimeOffset now,
        long nowArrivalTimestamp,
        TimeSpan maximumGap)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumGap, TimeSpan.Zero);
        if (packets.Count == 0)
        {
            return 0;
        }

        TransportPacket last = packets[^1];
        if (last.Direction != PacketDirection.Receive
            || last.Message is not null
            || GetElapsedToNow(last, now, nowArrivalTimestamp) >= maximumGap)
        {
            return packets.Count;
        }

        int pendingStart = packets.Count - 1;
        long bytes = last.Data.Length;
        // A continuous stream may never reach the idle gap.
        while (true)
        {
            if (bytes >= 256 * 1024 || pendingStart < packets.Count - 4096
                || GetElapsedToNow(packets[pendingStart], now, nowArrivalTimestamp) >= TimeSpan.FromMilliseconds(100))
            {
                return packets.Count;
            }
            if (pendingStart == 0)
            {
                break;
            }
            TransportPacket previous = packets[pendingStart - 1];
            TransportPacket current = packets[pendingStart];
            TimeSpan gap = GetElapsed(previous, current);
            if (previous.Direction != PacketDirection.Receive
                || previous.Message is not null
                || gap < TimeSpan.Zero
                || gap > maximumGap
                || !string.Equals(previous.Endpoint, current.Endpoint, StringComparison.Ordinal))
            {
                break;
            }
            pendingStart--;
            bytes += previous.Data.Length;
        }

        return pendingStart;
    }

    public static IReadOnlyList<TransportPacket> CoalesceAdjacentReceives(
        IEnumerable<TransportPacket> packets,
        TimeSpan maximumGap,
        int maximumBatchBytes = 256 * 1024)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumGap, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumBatchBytes, 1);

        List<TransportPacket> result = [];
        List<TransportPacket> run = [];
        int bytes = 0;
        foreach (TransportPacket packet in packets)
        {
            if (packet.Direction != PacketDirection.Receive || packet.Message is not null)
            {
                Flush();
                result.Add(packet);
                continue;
            }
            if (run.Count > 0)
            {
                TimeSpan gap = GetElapsed(run[^1], packet);
                if (gap < TimeSpan.Zero || gap > maximumGap || run[^1].Endpoint != packet.Endpoint
                    || packet.Data.Length > maximumBatchBytes - bytes)
                {
                    Flush();
                }
            }
            run.Add(packet);
            bytes += packet.Data.Length;
        }
        Flush();
        return result;

        void Flush()
        {
            if (run.Count == 0) return;
            if (run.Count == 1)
            {
                result.Add(run[0]);
            }
            else
            {
                byte[] merged = new byte[bytes];
                int offset = 0;
                foreach (TransportPacket item in run)
                {
                    item.Data.CopyTo(merged, offset);
                    offset += item.Data.Length;
                }
                result.Add(run[0] with
                {
                    Data = merged,
                    EndTimestamp = run[^1].EndTimestamp,
                    EndArrivalTimestamp = run[^1].EndArrivalTimestamp
                });
            }
            run.Clear();
            bytes = 0;
        }
    }

    private static TimeSpan GetElapsed(TransportPacket earlier, TransportPacket later)
    {
        if (earlier.ArrivalTimestamp > 0 && later.ArrivalTimestamp > 0)
        {
            return Stopwatch.GetElapsedTime(earlier.ArrivalTimestamp, later.ArrivalTimestamp);
        }

        return later.Timestamp - earlier.Timestamp;
    }

    private static TimeSpan GetElapsedToNow(
        TransportPacket packet,
        DateTimeOffset now,
        long nowArrivalTimestamp)
    {
        if (packet.ArrivalTimestamp > 0 && nowArrivalTimestamp > 0)
        {
            return Stopwatch.GetElapsedTime(packet.ArrivalTimestamp, nowArrivalTimestamp);
        }

        return now - packet.Timestamp;
    }
}
