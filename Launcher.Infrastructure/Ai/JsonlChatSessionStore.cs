/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Launcher.Application.Services.Ai;
using Launcher.Domain.Models.Ai;
using Microsoft.Extensions.Logging;

namespace Launcher.Infrastructure.Ai;

public sealed class JsonlChatSessionStore(LauncherPathProvider paths, ILogger<JsonlChatSessionStore> logger)
    : IChatSessionStore
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };

    private readonly string directory = Path.Combine(paths.AiDataDirectory, "sessions");

    private sealed record Header(string Type, Guid Id, string Title, DateTimeOffset Timestamp);

    public Task<IReadOnlyList<ChatSessionSummary>> ListAsync(CancellationToken cancellationToken = default) =>
        Task.Run<IReadOnlyList<ChatSessionSummary>>(() =>
        {
            if (!Directory.Exists(directory))
                return [];

            var history = new List<ChatSessionSummary>();
            foreach (var file in new DirectoryInfo(directory).EnumerateFiles("*.jsonl"))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(file.Name), "N", out var id))
                    continue;

                try
                {
                    using var reader = file.OpenText();
                    var header = ReadHeader(reader, id);
                    history.Add(new(id, header.Title, file.LastWriteTimeUtc));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
                {
                    logger.LogWarning("Skipping unreadable AI session. Session={SessionId} Type={Type}", id, ex.GetType().Name);
                }
            }

            return history.OrderByDescending(item => item.UpdatedAt).ToArray();
        }, cancellationToken);

    public Task<ChatSession> LoadAsync(Guid id, CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            using var reader = File.OpenText(SessionPath(id));
            ReadHeader(reader, id);
            var messages = new List<ChatMessage>();
            var seen = new HashSet<Guid>();
            while (reader.ReadLine() is { } line)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var message = JsonSerializer.Deserialize<ChatMessage>(line, Options);
                if (message is null || message.Id == Guid.Empty || !seen.Add(message.Id)
                    || message.ParentId != messages.LastOrDefault()?.Id
                    || message.Parts is not { Count: > 0 }
                    || message.Parts.Any(part => part?.Text is null
                        || part.State is not (ChatPartState.Done or ChatPartState.Error)))
                    throw new InvalidDataException();

                messages.Add(message);
            }

            if (messages.Count == 0)
                throw new InvalidDataException();

            return new ChatSession(id, messages);
        }, cancellationToken);

    public Task AppendAsync(Guid sessionId, ChatMessage message, CancellationToken cancellationToken) =>
        Task.Run(() =>
        {
            Directory.CreateDirectory(directory);
            var path = SessionPath(sessionId);
            var first = message.ParentId is null;
            using var file = new FileStream(path, first ? FileMode.CreateNew : FileMode.Open,
                FileAccess.ReadWrite, FileShare.None);
            var size = file.Length;
            if (!first && ReadLastId(file) != message.ParentId)
                throw new InvalidDataException();

            file.Position = size;
            try
            {
                if (first)
                {
                    var title = new ChatSession(sessionId, [message]).Summary().Title;
                    WriteLine(file, new Header("session", sessionId, title, message.Timestamp));
                }

                WriteLine(file, message);
                file.Flush(flushToDisk: true);
            }
            catch
            {
                file.SetLength(size);
                if (first)
                {
                    file.Dispose();
                    File.Delete(path);
                }
                throw;
            }
        }, cancellationToken);

    private string SessionPath(Guid id) => Path.Combine(directory, $"{id:N}.jsonl");

    private static Header ReadHeader(StreamReader reader, Guid id)
    {
        var header = JsonSerializer.Deserialize<Header>(reader.ReadLine() ?? string.Empty, Options);
        if (header is not { Type: "session" } || header.Id != id || string.IsNullOrWhiteSpace(header.Title))
            throw new InvalidDataException();
        return header;
    }

    private static void WriteLine<T>(Stream file, T value)
    {
        JsonSerializer.Serialize(file, value, Options);
        file.WriteByte((byte)'\n');
    }

    // Verify the leaf while holding the write lock. Never overwrite a partial line or a concurrent turn.
    private static Guid ReadLastId(FileStream file)
    {
        if (file.Length < 2)
            throw new InvalidDataException();

        file.Position = file.Length - 1;
        if (file.ReadByte() != '\n')
            throw new InvalidDataException();

        Span<byte> buffer = stackalloc byte[4096];
        var end = file.Length - 1;
        while (end > 0)
        {
            var count = (int)Math.Min(end, buffer.Length);
            end -= count;
            file.Position = end;
            file.ReadExactly(buffer[..count]);
            var index = buffer[..count].LastIndexOf((byte)'\n');
            if (index < 0)
                continue;

            file.Position = end + index + 1;
            using var document = JsonDocument.Parse(file);
            return document.RootElement.GetProperty("id").GetGuid();
        }
        throw new InvalidDataException();
    }
}
