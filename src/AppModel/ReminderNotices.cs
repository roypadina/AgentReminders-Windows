using System.Buffers.Binary;
using System.Text;

namespace AgentReminders;

internal enum EndedBy { You, App, Rule, Agent, Phone, Elsewhere }
internal enum Why { Acted, Dismissed, TimedOut, Replaced, Resolved, Snoozed }

internal static class ReminderNotices
{
    internal static Guid Id(Reminder r) => Id(FormattableString.Invariant($"{r.Id}@{(long)r.DueAt.Unix()}"));

    // NoticeHistory.id(from:) uses two prefixed FNV-1a hashes, in UUID byte order.
    internal static Guid Id(string reference)
    {
        const ulong offset = 14_695_981_039_346_656_037;
        const ulong prime = 1_099_511_628_211;
        var first = unchecked(offset * prime);
        var second = unchecked((offset ^ 1) * prime);
        foreach (var value in Encoding.UTF8.GetBytes(reference))
        {
            first = unchecked((first ^ value) * prime);
            second = unchecked((second ^ value) * prime);
        }
        Span<byte> bytes = stackalloc byte[16];
        BinaryPrimitives.WriteUInt64BigEndian(bytes, first);
        BinaryPrimitives.WriteUInt64BigEndian(bytes[8..], second);
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x80);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes, bigEndian: true);
    }
}
