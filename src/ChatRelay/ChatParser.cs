using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace ChatRelay
{
    internal sealed class ChatMessage { public int Channel; public string Sender; public string Text; }
    internal static class ChatParser
    {
        internal static readonly int[] Channels = new[] { 10,11,12,13,14,15,16,17,18,19,20,21,22,23,24,27,28,29,30,32,36,37,101,102,103,104,105,106,107,56,57,58,60 };
        private static readonly HashSet<int> Supported = new HashSet<int>(Channels);
        private static readonly Regex Timestamp = new Regex(@"^\[\d{2}:\d{2}:\d{2}\.\d{3}\] ");
        internal static bool IsSupported(int channel) => Supported.Contains(channel);
        internal static string ChannelKey(int channel) => channel >= 16 && channel <= 23 ? "LS " + (channel - 15) : channel >= 101 && channel <= 107 ? "CWLS " + (channel - 99) : channel == 37 ? "CWLS 1" : "Channel" + channel;
        internal static bool TryParse(string line, out ChatMessage message) =>
            TryParseEvent(false, null, line, out message);

        private static int ChatPrefixLength(string line)
        {
            if (line == null || line.Length < 3) return 0;
            if (line[0] == '0' && line[1] == '0' && (line[2] == '|' || line[2] == ':')) return 3;

            // Avoid regex work on the high-volume combat records, including timestamped ones.
            const int timestampLength = 15; // "[hh:mm:ss.fff] "
            const string chatHeader = "ChatLog 00:";
            int start = line[0] == '[' ? timestampLength : 0;
            if (line.Length < start + 3) return 0;
            if (line[start] == 'C' && string.CompareOrdinal(line, start, chatHeader, 0, chatHeader.Length) == 0)
                return start == 0 || Timestamp.IsMatch(line) ? start + chatHeader.Length : 0;
            if (start != 0 && line[start] == '0' && line[start + 1] == '0' && line[start + 2] == ':' && Timestamp.IsMatch(line))
                return start + 3;
            return 0;
        }

        internal static bool TryParseEvent(bool isImport, string original, string formatted,
            out ChatMessage message, HashSet<int> selected = null)
        {
            message = null;
            if (isImport) return false;

            // A recognized original always wins, even when malformed, filtered or unselected.
            var line = original;
            int start = ChatPrefixLength(line);
            if (start == 0)
            {
                line = formatted;
                start = ChatPrefixLength(line);
            }
            if (start == 0 || line.Length > 32768) return false;
            char separator = line[start - 1];
            if (separator == '|')
            {
                int timestampEnd = line.IndexOf('|', start);
                if (timestampEnd < 0) return false;
                start = timestampEnd + 1;
            }
            if (!TryReadChannel(line, start, separator, out int channel)) return false;
            if (!IsSupported(channel) || (selected != null && !selected.Contains(channel))) return false;

            int senderStart = start + 5;
            int senderEnd = line.IndexOf(separator, senderStart);
            if (senderEnd < 0) return false;
            int bodyStart = senderEnd + 1;
            // Only the last pipe separates the checksum. Earlier pipes belong to the message.
            int end = separator == '|' ? line.LastIndexOf('|') : line.Length;
            if (separator == ':')
            {
                if (line[end - 1] == '\n') end--;
                if (line.IndexOf('\n', bodyStart, end - bodyStart) >= 0) return false;
            }
            if (end <= bodyStart) return false;
            var sender = line.Substring(senderStart, senderEnd - senderStart);
            var body = line.Substring(bodyStart, end - bodyStart);
            if (string.IsNullOrWhiteSpace(body) || IsPluginDiagnostic(channel, sender, body)) return false;
            message = new ChatMessage { Channel = channel, Sender = sender, Text = body };
            return true;
        }

        private static bool TryReadChannel(string line, int start, char separator, out int channel)
        {
            channel = 0;
            if (start + 4 >= line.Length || line[start + 4] != separator) return false;
            int raw = 0;
            for (int i = start; i < start + 4; i++)
            {
                char c = line[i];
                if (c >= '0' && c <= '9') raw = raw * 16 + c - '0';
                else if (c >= 'A' && c <= 'F') raw = raw * 16 + c - 'A' + 10;
                else if (c >= 'a' && c <= 'f') raw = raw * 16 + c - 'a' + 10;
                else
                {
                    // The network format historically accepted padded hexadecimal fields.
                    if (separator != '|' || !int.TryParse(line.Substring(start, 4), NumberStyles.HexNumber,
                        CultureInfo.InvariantCulture, out raw)) return false;
                    break;
                }
            }
            channel = raw & 0x7f;
            return true;
        }

        internal static bool IsPluginDiagnostic(int channel, string sender, string body)
        {
            // Hojoring injects ACT ChatLog/Echo entries; they are not game chat.
            // Match only the diagnostic prefix, never ordinary mentions of the plugin in conversation.
            return (channel == 56 || channel == 57 || channel == 58 || channel == 60) &&
                ((sender ?? "").TrimStart().StartsWith("Hojoring>", StringComparison.OrdinalIgnoreCase) ||
                 (body ?? "").TrimStart().StartsWith("Hojoring>", StringComparison.OrdinalIgnoreCase));
        }
        internal static string Format(ChatMessage message, string language, bool names)
        {
            string channel = Localization.Get(language, ChannelKey(message.Channel));
            var output = new StringBuilder((message.Text?.Length ?? 0) + channel.Length + 48);
            output.Append(@"\[");
            AppendEscaped(output, channel);
            output.Append(@"\] ");
            if (names && !string.IsNullOrEmpty(message.Sender))
            {
                AppendEscaped(output, message.Sender);
                output.Append(": ");
            }
            AppendEscaped(output, message.Text ?? string.Empty);
            return output.ToString();
        }

        private static void AppendEscaped(StringBuilder output, string value)
        {
            const string markdown = @"\`*_{}[]()<>~|";
            int start = 0;
            for (int i = 0; i < value.Length; i++)
            {
                if (markdown.IndexOf(value[i]) < 0) continue;
                output.Append(value, start, i - start);
                output.Append('\\');
                start = i;
            }
            output.Append(value, start, value.Length - start);
        }
        internal static IEnumerable<string> Split(string text)
        {
            for (int offset = 0; offset < text.Length;) { var count = Math.Min(1900, text.Length - offset); if (offset + count < text.Length && char.IsHighSurrogate(text[offset + count - 1])) count--; yield return text.Substring(offset, count); offset += count; }
        }
    }
}
