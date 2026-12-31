/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

namespace Launcher.Application.Services.Ai;

// A navigation hint only. A selected instance is never a linked or authorized target.
public sealed record AgentEnvironment(string Page, string? SelectedInstanceName);
