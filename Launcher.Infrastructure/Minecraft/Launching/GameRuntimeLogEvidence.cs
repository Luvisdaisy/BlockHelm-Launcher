/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Text.RegularExpressions;
using Launcher.Application.Services;

namespace Launcher.Infrastructure.Minecraft;

// Only consume the current process's captured output. Never retain or expose log lines.
internal sealed class GameRuntimeLogEvidence
{
    // UTF-8 bytes for 加入了游戏 decoded as GBK. The final byte also consumes
    // the first ']' of the CDATA terminator in a log4j message.
    private const string GbkDecodedJoinSuffix = "\u9354\u72B2\u53C6\u6D5C\u55D8\u7236\u93B4\u5EEC";
    private static readonly Regex LocalLogin = new(
        @"^(?<name>[A-Za-z0-9_]{1,16})\[local:E:[^\]\r\n]+\] logged in with entity id [0-9]+ at ",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    private static readonly Regex PlainServerLine = new(
        @"^(?:\[[0-9]{2}:[0-9]{2}:[0-9]{2}\]\s*)?\[Server thread/INFO\]: (?<message>.*)$",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    private static readonly Regex SpawnChunks = new(
        @"^Loading [0-9]+ chunks for player spawn\.\.\.",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    private readonly object sync = new();
    private readonly Dictionary<string, bool> serverEvents = new(StringComparer.Ordinal);
    private bool integratedServer;
    private bool loading;
    private bool entered;
    private string? localPlayer;

    public void Observe(string line) => Observe("stdout", line);

    public void Observe(string source, string line)
    {
        lock (sync)
        {
            var plain = PlainServerLine.Match(line);
            string? message = plain.Success ? plain.Groups["message"].Value : null;
            var trimmed = line.TrimStart();
            if (trimmed.StartsWith("<log4j:Event ", StringComparison.Ordinal))
            {
                var end = trimmed.IndexOf('>');
                var header = end < 0 ? "" : trimmed[..end];
                serverEvents[source] = header.Contains("thread=\"Server thread\"", StringComparison.Ordinal)
                                       && header.Contains("level=\"INFO\"", StringComparison.Ordinal);
            }

            if (serverEvents.GetValueOrDefault(source))
            {
                const string start = "<log4j:Message><![CDATA[";
                const string end = "]]></log4j:Message>";
                var startIndex = line.IndexOf(start, StringComparison.Ordinal);
                var endIndex = startIndex < 0 ? -1 : line.IndexOf(end, startIndex + start.Length, StringComparison.Ordinal);
                if (startIndex >= 0 && endIndex < 0)
                {
                    const string damagedEnd = "]></log4j:Message>";
                    var damagedEndIndex = line.IndexOf(damagedEnd, startIndex + start.Length, StringComparison.Ordinal);
                    if (damagedEndIndex >= 0 && line.AsSpan(startIndex + start.Length, damagedEndIndex - startIndex - start.Length)
                            .EndsWith(GbkDecodedJoinSuffix, StringComparison.Ordinal))
                        endIndex = damagedEndIndex;
                }
                if (endIndex >= 0)
                    message = line[(startIndex + start.Length)..endIndex];
            }

            if (trimmed.Contains("</log4j:Event>", StringComparison.Ordinal))
                serverEvents.Remove(source);

            if (message is null)
                return;

            // Recent clients prefix localized join announcements in the console
            // even when latest.log contains just the translated message.
            const string systemChat = "System chat: ";
            if (message.StartsWith(systemChat, StringComparison.Ordinal))
                message = message[systemChat.Length..];

            if (message.StartsWith("Starting integrated minecraft server version ", StringComparison.Ordinal))
                integratedServer = true;
            else if (integratedServer && (message.StartsWith("Preparing level \"", StringComparison.Ordinal)
                         || message.StartsWith("Preparing start region for dimension ", StringComparison.Ordinal)
                         || message.StartsWith("准备生成区域中：", StringComparison.Ordinal)
                         || SpawnChunks.IsMatch(message)))
                loading = true;
            else if (integratedServer && LocalLogin.Match(message) is { Success: true } login)
                localPlayer = login.Groups["name"].Value;
            else if (localPlayer is not null && (message.Equals(localPlayer + " joined the game", StringComparison.Ordinal)
                         || message.Equals(localPlayer + "加入了游戏", StringComparison.Ordinal)
                         || message.Equals(localPlayer + GbkDecodedJoinSuffix, StringComparison.Ordinal)))
            {
                entered = true;
                localPlayer = null;
            }
        }
    }

    public GameRuntimeEvidence Snapshot(bool windowVisible)
    {
        lock (sync)
            return new(windowVisible, loading, entered);
    }
}
