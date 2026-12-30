/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Collections.Immutable;

namespace Launcher.Domain.Models.Ai;

public static class ModRecommendations
{
    public static ImmutableArray<string> Performance { get; } =
        ["Sodium", "Lithium", "FerriteCore", "ImmediatelyFast", "EntityCulling", "Sodium Extra"];

    public static ImmutableArray<string> Convenience { get; } =
        ["Mod Menu", "Cloth Config", "Xaero's Minimap", "AppleSkin", "JEI", "Jade", "Mouse Tweaks", "Not Enough Animations"];

    public static ImmutableArray<string> OnRequest { get; } =
        ["Iris Shaders", "Xaero's World Map", "Zoomify", "3D Skin Layers", "More Culling", "Dynamic FPS"];
}
