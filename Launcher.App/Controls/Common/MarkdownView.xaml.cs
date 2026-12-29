/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Launcher.App.Resources;
using Markdig;
using Markdig.Syntax;
using Serilog;

namespace Launcher.App.Controls;

public partial class MarkdownView : UserControl
{
    internal const int MaximumMarkdownCharacters = 64 * 1024;

    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UseEmphasisExtras()
        .UseCjkFriendlyEmphasis()
        .UsePipeTables()
        .UseTaskLists()
        .UseAutoLinks()
        .DisableHtml()
        .Build();

    private readonly Func<string, MarkdownDocument> parser;
    private int tailOffset;
    private int tailIndex;

    public static readonly DependencyProperty IncrementalProperty = DependencyProperty.Register(
        nameof(Incremental), typeof(bool), typeof(MarkdownView), new PropertyMetadata(false, OnPresentationChanged));

    public bool Incremental
    {
        get => (bool)GetValue(IncrementalProperty);
        set => SetValue(IncrementalProperty, value);
    }

    public static readonly DependencyProperty MarkdownProperty = DependencyProperty.Register(
        nameof(Markdown),
        typeof(string),
        typeof(MarkdownView),
        new PropertyMetadata(string.Empty, OnPresentationChanged));

    public static readonly DependencyProperty LinkCommandProperty = DependencyProperty.Register(
        nameof(LinkCommand),
        typeof(ICommand),
        typeof(MarkdownView),
        new PropertyMetadata(null, OnPresentationChanged));

    public static readonly DependencyProperty CopyCodeCommandProperty = DependencyProperty.Register(
        nameof(CopyCodeCommand), typeof(ICommand), typeof(MarkdownView),
        new PropertyMetadata(null, OnPresentationChanged));

    public MarkdownView()
        : this(source => Markdig.Markdown.Parse(source, Pipeline))
    {
    }

    internal MarkdownView(Func<string, MarkdownDocument> parser)
    {
        this.parser = parser ?? throw new ArgumentNullException(nameof(parser));
        InitializeComponent();
    }

    public string Markdown
    {
        get => (string)GetValue(MarkdownProperty);
        set => SetValue(MarkdownProperty, value);
    }

    public ICommand? LinkCommand
    {
        get => (ICommand?)GetValue(LinkCommandProperty);
        set => SetValue(LinkCommandProperty, value);
    }

    public ICommand? CopyCodeCommand
    {
        get => (ICommand?)GetValue(CopyCodeCommandProperty);
        set => SetValue(CopyCodeCommandProperty, value);
    }

    internal IReadOnlyList<UIElement> RenderedElements => ContentPanel.Children.Cast<UIElement>().ToArray();

    private static void OnPresentationChanged(DependencyObject dependencyObject, DependencyPropertyChangedEventArgs e)
    {
        var view = (MarkdownView)dependencyObject;
        var append = view.Incremental && e.Property == MarkdownProperty
            && e.OldValue is string { Length: > 0 } old && e.NewValue is string current
            && current.StartsWith(old, StringComparison.Ordinal);
        view.RenderMarkdown(append);
    }

    private void RenderMarkdown(bool append)
    {
        if (!append)
        {
            tailIndex = tailOffset = 0;
            ContentPanel.Children.Clear();
        }
        if (string.IsNullOrWhiteSpace(Markdown))
            return;

        // Keep the existing release-notes limit. Chat must show the full saved transcript.
        var truncated = false;
        var source = Incremental ? Markdown : LimitMarkdown(Markdown, out truncated);
        try
        {
            var tail = source[tailOffset..];
            var document = parser(tail);
            MarkdownWpfRenderer.Render(document, ContentPanel, tailIndex, LinkCommand, CopyCodeCommand);
            if (Incremental && document.Count > 0 && ContentPanel.Children.Count - tailIndex == document.Count)
            {
                // Markdig spans can start after indentation. Preserve the entire line for reparsing.
                var start = document[^1].Span.Start;
                if (start > 0 && start <= tail.Length)
                {
                    var offset = tail.LastIndexOf('\n', start - 1) + 1;
                    if (offset > 0)
                    {
                        tailOffset += offset;
                        tailIndex = ContentPanel.Children.Count - 1;
                    }
                }
            }
        }
        catch (Exception exception)
        {
            Log.Warning("Markdown rendering failed, falling back to plain text. Type={Type}", exception.GetType().Name);
            tailIndex = tailOffset = 0;
            ContentPanel.Children.Clear();
            ContentPanel.Children.Add(CreatePlainTextFallback(source));
        }
        if (truncated)
            ContentPanel.Children.Add(CreateTruncationNotice());
    }

    private static string LimitMarkdown(string markdown, out bool truncated)
    {
        truncated = markdown.Length > MaximumMarkdownCharacters;
        if (!truncated)
            return markdown;

        var length = MaximumMarkdownCharacters;
        if (char.IsHighSurrogate(markdown[length - 1]))
            length--;
        return markdown[..length];
    }

    private static TextBlock CreatePlainTextFallback(string text)
    {
        var block = MarkdownWpfRenderer.CreateBodyTextBlock();
        block.Text = text;
        block.Margin = new Thickness(0, 0, 0, 8);
        return block;
    }

    private static TextBlock CreateTruncationNotice()
    {
        var block = MarkdownWpfRenderer.CreateBodyTextBlock();
        block.Text = Strings.Markdown_ContentTruncated;
        block.Margin = new Thickness(0, 8, 0, 0);
        block.FontStyle = FontStyles.Italic;
        block.SetResourceReference(ForegroundProperty, "Brush.Text.Secondary");
        return block;
    }
}
