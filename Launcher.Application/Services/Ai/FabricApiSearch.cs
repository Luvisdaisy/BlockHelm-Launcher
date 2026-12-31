/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using Launcher.Domain.Models;

namespace Launcher.Application.Services.Ai;

// Catalog order is the provider's newest-first order. Each invocation checks at most
// twelve entries, in batches of three, and commits progress in catalog order.
internal sealed class FabricApiSearch
{
    private const int Budget = 12;
    private const int Concurrency = 3;
    private const int CheckpointLimit = 64;
    private readonly ConditionalWeakTable<AgentBuildState, Dictionary<SearchKey, SearchState>> searches = new();
    private readonly Dictionary<(SearchKey Key, int Count), Checkpoint> checkpoints = [];
    private readonly object checkpointLock = new();

    private readonly record struct SearchKey(string Game, string Loader, string Fingerprint);
    private sealed record Checkpoint(int Checked, bool Unknown, string? Conflict);
    private sealed class SearchState
    {
        internal readonly SemaphoreSlim Gate = new(1, 1);
        internal int Checked;
        internal bool Unknown;
        internal string? Conflict;
        internal ModrinthVersionInfo? Found;
    }

    internal sealed record Result(bool Pending, int Checked, int Total, string Fingerprint,
        ModrinthVersionInfo? Api, string? Issue);

    private static SearchKey Key(string game, string loader, ModrinthVersionInfo[] candidates)
    {
        // Include the order and stable flag of the complete catalog in the checkpoint.
        var bytes = JsonSerializer.SerializeToUtf8Bytes(candidates.Select(a => new { a.VersionId, a.VersionNumber, a.IsStable }));
        return new(game, loader, Convert.ToHexString(SHA256.HashData(bytes)));
    }

    private SearchState State(AgentBuildState build, SearchKey key)
    {
        var entries = searches.GetOrCreateValue(build);
        lock (entries)
        {
            if (!entries.TryGetValue(key, out var state))
                entries[key] = state = new();
            return state;
        }
    }

    internal bool Restore(AgentBuildState build, string game, string loader, ModrinthVersionInfo[] apis,
        int checkedCount, string fingerprint)
    {
        var key = Key(game, loader, apis);
        if (key.Fingerprint != fingerprint)
            return false;
        Checkpoint? checkpoint;
        lock (checkpointLock)
            checkpoints.TryGetValue((key, checkedCount), out checkpoint);
        if (checkpoint is null)
            return false;
        var state = State(build, key);
        if (!state.Gate.Wait(0))
            return false;
        try
        {
            if (state.Found is not null || state.Checked > checkpoint.Checked)
                return false;
            state.Checked = checkpoint.Checked;
            state.Unknown = checkpoint.Unknown;
            state.Conflict = checkpoint.Conflict;
            return true;
        }
        finally { state.Gate.Release(); }
    }

    internal async Task<Result> SearchAsync(AgentBuildState build, string game, string loader,
        ModrinthVersionInfo[] apis, Func<ModrinthVersionInfo, Task<string?>> validate, CancellationToken ct)
    {
        var key = Key(game, loader, apis);
        var candidates = apis.Where(a => a.IsStable).ToArray();
        var state = State(build, key);
        await state.Gate.WaitAsync(ct);
        try
        {
            var end = Math.Min(candidates.Length, state.Checked + Budget);
            while (state.Found is null && state.Checked < end)
            {
                ct.ThrowIfCancellationRequested();
                var batch = candidates.Skip(state.Checked).Take(Math.Min(Concurrency, end - state.Checked)).ToArray();
                var issues = await Task.WhenAll(batch.Select(validate));
                ct.ThrowIfCancellationRequested();
                for (var i = 0; i < batch.Length; i++)
                {
                    state.Checked++;
                    if (issues[i] is null)
                    {
                        state.Found = batch[i];
                        break;
                    }
                    if (issues[i] == "api_unavailable")
                        state.Unknown = true;
                    else
                        state.Conflict ??= issues[i];
                }
            }
            if (state.Found is not null)
                return new(false, state.Checked, candidates.Length, key.Fingerprint, state.Found, null);
            if (state.Checked == candidates.Length)
                return new(false, state.Checked, candidates.Length, key.Fingerprint, null,
                    state.Unknown ? "api_unavailable" : state.Conflict ?? "api_unavailable");

            lock (checkpointLock)
            {
                if (checkpoints.Count >= CheckpointLimit)
                    checkpoints.Remove(checkpoints.Keys.First());
                checkpoints[(key, state.Checked)] = new(state.Checked, state.Unknown, state.Conflict);
            }
            return new(true, state.Checked, candidates.Length, key.Fingerprint, null, null);
        }
        finally { state.Gate.Release(); }
    }
}
