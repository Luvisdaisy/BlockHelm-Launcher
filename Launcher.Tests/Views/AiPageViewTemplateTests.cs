/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Xml.Linq;
using Launcher.Tests.Helpers;

namespace Launcher.Tests.Views;

public sealed class AiPageViewTemplateTests
{
    // A bare ContentPresenter inside a DataTemplate renders the DataContext again and
    // re-applies the same implicit DataTemplate, overflowing the stack while rendering.
    [Fact]
    public void DataTemplatesNeverBindContentPresentersImplicitlyToTheDataContext()
    {
        var path = Path.Combine(TestRepository.ProjectDirectory("Launcher.App"), "Views", "Ai", "AiPageView.xaml");
        var document = XDocument.Load(path);
        XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

        var unbound = document.Descendants(presentation + "DataTemplate")
            .SelectMany(template => template.Descendants(presentation + "ContentPresenter"))
            .Where(presenter => presenter.Attribute("Content") is null)
            .ToArray();

        Assert.Empty(unbound);
    }
}
