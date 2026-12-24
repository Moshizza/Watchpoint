using System.Buffers.Binary;
using Makaretu.Dns;

namespace Watchpoint.Api.Internal.Discovery;

/// <summary>
/// Reads the questions of a multicast DNS query, which anyone on the network can send. The library is given only a question
/// section that was checked here: it follows names without any limit of its own (a long one costs memory with the square of
/// its labels), and its records are not needed to answer.
/// </summary>
internal static class DnsSdQuery
{
    /// <summary>The most questions read from one query.</summary>
    public const int MaxQuestions = 128;

    private const int HeaderLength = 12;
    private const int MaxNameLength = 255;

    /// <summary>The query with its questions, or <see langword="null"/> when the datagram is not one this node can answer.</summary>
    /// <param name="datagram">The received datagram.</param>
    /// <returns>The query.</returns>
    public static Message? Read(byte[] datagram)
    {
        ArgumentNullException.ThrowIfNull(datagram);
        if (datagram.Length < HeaderLength || (datagram[2] & 0x80) != 0)
        {
            return null; // Too short, or a response.
        }

        var questions = BinaryPrimitives.ReadUInt16BigEndian(datagram.AsSpan(4));
        if (questions is 0 or > MaxQuestions)
        {
            return null;
        }

        // The expanded length of the name starting at each label: a compression pointer may only go back to one of these.
        var lengths = new Dictionary<int, int>();
        var labels = new List<(int Start, int Before)>();
        var at = HeaderLength;
        for (var question = 0; question < questions; question++)
        {
            labels.Clear();
            var length = 0;
            while (true)
            {
                if (at >= datagram.Length)
                {
                    return null;
                }

                var first = datagram[at];
                if (first == 0)
                {
                    length++;
                    at++;
                    break;
                }

                if ((first & 0xC0) == 0xC0)
                {
                    if (at + 1 >= datagram.Length || !lengths.TryGetValue(((first & 0x3F) << 8) | datagram[at + 1], out var rest))
                    {
                        return null;
                    }

                    length += rest;
                    at += 2;
                    break;
                }

                if (first > 63)
                {
                    return null;
                }

                labels.Add((at, length));
                length += first + 1;
                at += first + 1;
                if (length > MaxNameLength)
                {
                    return null;
                }
            }

            if (length > MaxNameLength || at + 4 > datagram.Length)
            {
                return null;
            }

            foreach (var (start, before) in labels)
            {
                lengths[start] = length - before;
            }

            at += 4; // Type and class.
        }

        var section = datagram[..at];
        section.AsSpan(6, 6).Clear(); // No answer, authority or additional records.
        return (Message)new Message().Read(section);
    }
}
