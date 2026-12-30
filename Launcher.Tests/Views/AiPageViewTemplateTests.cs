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

    [Fact]
    public void UserMessageKeepsSelectableTextAndCopyOutsideTheBubble()
    {
        XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        var template = Template("UserChatMessageViewModel");
        var bubble = template.Descendants(presentation + "Border")
            .Single(element => element.Attribute("Background")?.Value.Contains("Brush.Accent.Selection") == true);

        Assert.Empty(bubble.Descendants(presentation + "Button"));
        var text = bubble.Descendants(presentation + "TextBox").Single();
        Assert.Equal("True", text.Attribute("IsReadOnly")?.Value);
        var copy = template.Elements(presentation + "StackPanel").Elements(presentation + "Button").Single();
        Assert.Equal("{Binding Text}", copy.Attribute("CommandParameter")?.Value);
    }

    [Fact]
    public void ProcessPartsHaveNoCopyActionAndOnlyTheConclusionOwnsTheCopyButton()
    {
        XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        Assert.Empty(Template("ChatPartViewModel").Descendants(presentation + "Button"));

        var turn = Template("ChatTurnViewModel");
        var copy = turn.Descendants(presentation + "Button")
            .Single(button => button.Attribute("CommandParameter")?.Value == "{Binding Conclusion}");
        Assert.Equal("CopyMessage", copy.Attribute("Style")?.Value.Replace("{StaticResource ", "").Replace("}", ""));
    }

    private static XElement Template(string viewModel)
    {
        var path = Path.Combine(TestRepository.ProjectDirectory("Launcher.App"), "Views", "Ai", "AiPageView.xaml");
        XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        return XDocument.Load(path).Descendants(presentation + "DataTemplate")
            .Single(template => template.Attribute("DataType")?.Value == $"{{x:Type vm:{viewModel}}}");
    }
}
