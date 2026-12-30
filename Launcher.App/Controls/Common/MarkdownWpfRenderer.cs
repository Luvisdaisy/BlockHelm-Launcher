/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using Launcher.App.Resources;
using Markdig.Extensions.Tables;
using Markdig.Extensions.TaskLists;
using MarkdownTable = Markdig.Extensions.Tables.Table;
using MarkdownTableRow = Markdig.Extensions.Tables.TableRow;
using MarkdownTableCell = Markdig.Extensions.Tables.TableCell;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using MarkdownInline = Markdig.Syntax.Inlines.Inline;
using WpfInline = System.Windows.Documents.Inline;

namespace Launcher.App.Controls;

internal static class MarkdownWpfRenderer
{
    internal const int MaximumRenderDepth = 16;

    public static void Render(MarkdownDocument document, Panel target, int start,
        ICommand? linkCommand, ICommand? copyCodeCommand)
    {
        RenderBlocks(document, target, linkCommand, new RenderState(copyCodeCommand), 0, start);
    }

    internal static TextBlock CreateBodyTextBlock()
    {
        var block = new TextBlock
        {
            FontSize = 14,
            LineHeight = 21,
            TextWrapping = TextWrapping.Wrap
        };
        block.SetResourceReference(TextBlock.FontFamilyProperty, "LauncherFontFamily");
        block.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text.Primary");
        return block;
    }

    private static void RenderBlocks(
        ContainerBlock container,
        Panel target,
        ICommand? linkCommand,
        RenderState state,
        int depth,
        int start = 0)
    {
        CheckDepth(depth);
        var index = start;
        foreach (var block in container)
        {
            // An append may extend the old tail and add any number of new blocks.
            var previous = index < target.Children.Count ? target.Children[index] : null;
            UIElement? element = block switch
            {
                HeadingBlock or ParagraphBlock => RenderText((LeafBlock)block, linkCommand, state, depth, previous as TextBlock),
                ListBlock list => CreateList(list, linkCommand, state, depth, previous as StackPanel),
                QuoteBlock quote => CreateQuote(quote, linkCommand, state, depth, previous as Border),
                MarkdownTable table => CreateTable(table, linkCommand, state, depth, previous as Border),
                ThematicBreakBlock => previous is Border { Child: null } ? previous : CreateThematicBreak(),
                CodeBlock code => CreateCodeBlock(code, state.CopyCodeCommand, previous as Border),
                LeafBlock leaf when leaf.Lines.Count > 0 => CreateFallback(leaf),
                _ => null
            };
            if (element is null)
                continue;
            if (previous is null)
                target.Children.Add(element);
            else if (previous != element)
            {
                target.Children.RemoveAt(index);
                target.Children.Insert(index, element);
            }
            index++;
        }
        if (index < target.Children.Count)
            target.Children.RemoveRange(index, target.Children.Count - index);
    }

    private static TextBlock CreateFallback(LeafBlock leaf)
    {
        var block = CreateBodyTextBlock();
        block.Text = leaf.Lines.ToString();
        block.Margin = new Thickness(0, 0, 0, 8);
        return block;
    }

    private static TextBlock RenderText(
        LeafBlock leaf,
        ICommand? linkCommand,
        RenderState state,
        int depth,
        TextBlock? previous)
    {
        var block = previous ?? CreateBodyTextBlock();
        // Appended markup can change emphasis, links, or even a paragraph into a heading.
        block.Inlines.Clear();
        if (leaf is HeadingBlock heading)
        {
            block.FontSize = heading.Level switch { 1 => 24, 2 => 20, 3 => 17, 4 => 15, _ => 14 };
            block.FontWeight = heading.Level <= 3 ? FontWeights.SemiBold : FontWeights.Medium;
            block.LineHeight = block.FontSize + 8;
            block.Margin = new Thickness(0, heading.Level == 1 ? 0 : 8, 0, 8);
        }
        else
        {
            block.FontSize = 14;
            block.LineHeight = 21;
            block.ClearValue(TextBlock.FontWeightProperty);
            block.Margin = new Thickness(0, 0, 0, 9);
        }
        AddInlines(block.Inlines, leaf.Inline, linkCommand, state, depth + 1);
        return block;
    }

    private static FrameworkElement CreateList(
        ListBlock list,
        ICommand? linkCommand,
        RenderState state,
        int depth,
        StackPanel? previous)
    {
        var panel = previous ?? new StackPanel();
        panel.Margin = new Thickness(depth == 0 ? 0 : 10, 0, 0, 8);
        var rowIndex = 0;
        var index = list.IsOrdered && int.TryParse(list.OrderedStart, out var orderedStart)
            ? orderedStart
            : 1;
        foreach (var child in list)
        {
            if (child is not ListItemBlock item)
                continue;

            if (rowIndex == panel.Children.Count)
            {
                var row = new Grid { Margin = new Thickness(0, 0, 0, 3) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                var marker = CreateBodyTextBlock();
                marker.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text.Secondary");
                row.Children.Add(marker);
                var body = new StackPanel();
                Grid.SetColumn(body, 1);
                row.Children.Add(body);
                panel.Children.Add(row);
            }
            var cells = ((Grid)panel.Children[rowIndex++]).Children;
            ((TextBlock)cells[0]).Text = list.IsOrdered ? $"{index}{list.OrderedDelimiter}" : "•";
            var content = (StackPanel)cells[1];
            RenderBlocks(item, content, linkCommand, state, depth + 1);
            TrimTrailingMargin(content);
            index++;
        }
        if (rowIndex < panel.Children.Count)
            panel.Children.RemoveRange(rowIndex, panel.Children.Count - rowIndex);

        return panel;
    }

    private static void TrimTrailingMargin(Panel panel)
    {
        if (panel.Children.Count == 0 || panel.Children[^1] is not FrameworkElement lastChild)
            return;

        var margin = lastChild.Margin;
        lastChild.Margin = new Thickness(margin.Left, margin.Top, margin.Right, 0);
    }

    private static Border CreateQuote(
        QuoteBlock quote,
        ICommand? linkCommand,
        RenderState state,
        int depth,
        Border? previous)
    {
        if (previous?.Child is StackPanel existing)
        {
            RenderBlocks(quote, existing, linkCommand, state, depth + 1);
            return previous;
        }
        var content = new StackPanel();
        RenderBlocks(quote, content, linkCommand, state, depth + 1);
        var border = new Border
        {
            BorderThickness = new Thickness(3, 0, 0, 0),
            Padding = new Thickness(10, 7, 10, 0),
            Margin = new Thickness(0, 2, 0, 11),
            Child = content
        };
        border.SetResourceReference(Border.BorderBrushProperty, "LauncherAccentBrush");
        border.SetResourceReference(Border.BackgroundProperty, "Brush.Markdown.QuoteBackground");
        return border;
    }

    private static FrameworkElement CreateTable(
        MarkdownTable table,
        ICommand? linkCommand,
        RenderState state,
        int depth,
        Border? previous)
    {
        var rows = table.OfType<MarkdownTableRow>().ToArray();
        var columnCount = Math.Max(table.ColumnDefinitions.Count, rows.Length == 0 ? 0 : rows.Max(row => row.Count));
        if (columnCount == 0)
            return new Border();

        // Avoid allocating a huge sparse rectangle for malformed input. The view
        // falls back to the complete plain text in this case.
        if ((long)columnCount * rows.Length > 32768)
            throw new InvalidOperationException();

        var grid = previous?.Child as Grid;
        var keep = 0;
        if (grid is null || grid.ColumnDefinitions.Count != columnCount)
        {
            grid = new Grid();
            for (var column = 0; column < columnCount; column++)
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        }
        else
        {
            // Only the unfinished last row can gain more cells or inline formatting.
            keep = Math.Max(0, Math.Min(rows.Length, grid.RowDefinitions.Count) - 1);
            grid.Children.RemoveRange(keep * columnCount, grid.Children.Count - keep * columnCount);
            grid.RowDefinitions.RemoveRange(keep, grid.RowDefinitions.Count - keep);
        }

        for (var rowIndex = keep; rowIndex < rows.Length; rowIndex++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var row = rows[rowIndex];
            var cells = new MarkdownTableCell?[columnCount];
            var position = 0;
            foreach (var candidate in row.OfType<MarkdownTableCell>())
            {
                var index = candidate.ColumnIndex < 0 ? position : candidate.ColumnIndex;
                if (index < columnCount)
                    cells[index] ??= candidate;
                position++;
            }
            for (var column = 0; column < columnCount; column++)
            {
                var cell = cells[column];
                var content = new StackPanel();
                if (cell is not null)
                {
                    RenderBlocks(cell, content, linkCommand, state, depth + 2);
                    TrimTrailingMargin(content);
                }
                if (row.IsHeader)
                    SetFontWeight(content, FontWeights.SemiBold);
                if (column < table.ColumnDefinitions.Count && table.ColumnDefinitions[column].Alignment is { } alignment)
                    ApplyAlignment(content, alignment);

                var cellBorder = new Border
                {
                    BorderThickness = new Thickness(0, 0, column < columnCount - 1 ? 1 : 0,
                        rowIndex < rows.Length - 1 ? 1 : 0),
                    Padding = new Thickness(10, 6, 10, 6),
                    Child = content
                };
                cellBorder.SetResourceReference(Border.BorderBrushProperty, "Brush.Markdown.Divider");
                if (row.IsHeader)
                    cellBorder.SetResourceReference(Border.BackgroundProperty, "Brush.Markdown.QuoteBackground");
                Grid.SetRow(cellBorder, rowIndex);
                Grid.SetColumn(cellBorder, column);
                if (cell is not null && cell.ColumnSpan > 1)
                    Grid.SetColumnSpan(cellBorder, Math.Min(cell.ColumnSpan, columnCount - column));
                grid.Children.Add(cellBorder);
            }
        }

        if (previous?.Child == grid)
            return previous;
        var border = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Margin = new Thickness(0, 2, 0, 11),
            Child = grid
        };
        border.SetResourceReference(Border.BorderBrushProperty, "Brush.Markdown.CodeBorder");
        return border;
    }

    private static void SetFontWeight(Panel content, FontWeight weight)
    {
        foreach (var child in content.Children)
        {
            if (child is TextBlock text)
                text.FontWeight = weight;
        }
    }

    private static void ApplyAlignment(Panel content, TableColumnAlign alignment)
    {
        var textAlignment = alignment switch
        {
            TableColumnAlign.Center => TextAlignment.Center,
            TableColumnAlign.Right => TextAlignment.Right,
            _ => TextAlignment.Left
        };
        foreach (var child in content.Children)
        {
            if (child is TextBlock text)
                text.TextAlignment = textAlignment;
        }
    }

    private static Border CreateThematicBreak()
    {
        var border = new Border
        {
            Height = 1,
            Margin = new Thickness(0, 8, 0, 14)
        };
        border.SetResourceReference(Border.BackgroundProperty, "Brush.Markdown.Divider");
        return border;
    }

    private static Border CreateCodeBlock(CodeBlock code, ICommand? copyCodeCommand, Border? previous)
    {
        var value = code.Lines.ToString().TrimEnd('\r', '\n');
        if (previous?.Child is DockPanel panel && panel.Children[0] is Button copy
            && panel.Children[1] is TextBlock body)
        {
            body.Text = value;
            copy.CommandParameter = value;
            return previous;
        }
        if (previous?.Child is TextBlock existing)
        {
            existing.Text = value;
            return previous;
        }
        var text = CreateBodyTextBlock();
        text.Text = value;
        text.FontSize = 13;
        text.LineHeight = 19;
        text.SetResourceReference(TextBlock.FontFamilyProperty, "LauncherMonospaceFontFamily");
        var border = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 2, 0, 11),
            Child = text
        };
        border.SetResourceReference(Border.BackgroundProperty, "Brush.Markdown.CodeBackground");
        border.SetResourceReference(Border.BorderBrushProperty, "Brush.Markdown.CodeBorder");
        if (copyCodeCommand is not null)
        {
            var button = new Button
            {
                ToolTip = Strings.Ai_CopyCode,
                Command = copyCodeCommand,
                CommandParameter = text.Text,
                VerticalAlignment = VerticalAlignment.Top,
                Content = new SvgIcon { IconKey = "general/general_copy", Width = 16, Height = 16 }
            };
            button.SetResourceReference(FrameworkElement.StyleProperty, "InlineIconButtonStyle");
            button.SetResourceReference(Control.ForegroundProperty, "Brush.Text.Secondary");
            DockPanel.SetDock(button, Dock.Right);
            border.Child = null;
            border.Child = new DockPanel { Children = { button, text } };
        }
        return border;
    }

    private static void AddInlines(
        InlineCollection target,
        ContainerInline? container,
        ICommand? linkCommand,
        RenderState state,
        int depth)
    {
        if (container is null)
            return;
        CheckDepth(depth);

        var current = container.FirstChild;
        while (current is not null)
        {
            var rendered = CreateInline(current, linkCommand, state, depth);
            if (rendered is not null)
                target.Add(rendered);
            current = current.NextSibling;
        }
    }

    private static WpfInline? CreateInline(
        MarkdownInline inline,
        ICommand? linkCommand,
        RenderState state,
        int depth)
    {
        switch (inline)
        {
            case LiteralInline literal:
                var literalText = StripEmoji(literal.Content.ToString());
                return literalText.Length == 0 ? null : new Run(literalText);
            case CodeInline code:
                var codeRun = new Run(code.Content);
                codeRun.SetResourceReference(TextElement.BackgroundProperty, "Brush.Markdown.CodeBackground");
                codeRun.SetResourceReference(TextElement.FontFamilyProperty, "LauncherMonospaceFontFamily");
                return codeRun;
            case LineBreakInline:
                return new LineBreak();
            case EmphasisInline emphasis:
                var emphasisSpan = new Span();
                if (emphasis.DelimiterChar == '~')
                    emphasisSpan.TextDecorations = TextDecorations.Strikethrough;
                else if (emphasis.DelimiterCount >= 2)
                    emphasisSpan.FontWeight = FontWeights.SemiBold;
                else
                    emphasisSpan.FontStyle = FontStyles.Italic;
                AddInlines(emphasisSpan.Inlines, emphasis, linkCommand, state, depth + 1);
                return emphasisSpan;
            case LinkInline link when link.IsImage:
                var imageAlt = new Span();
                AddInlines(imageAlt.Inlines, link, linkCommand, state, depth + 1);
                return imageAlt;
            case LinkInline link:
                return CreateLink(link, link.Url, linkCommand, state, depth);
            case AutolinkInline autolink:
                return CreateLink(null, autolink.Url, linkCommand, state, depth, autolink.Url);
            case HtmlEntityInline entity:
                return new Run(entity.Transcoded.ToString());
            case TaskList task:
                return new Run(task.Checked ? "[x]" : "[ ]");
            case ContainerInline container:
                var span = new Span();
                AddInlines(span.Inlines, container, linkCommand, state, depth + 1);
                return span;
            default:
                return null;
        }
    }

    internal static string StripEmoji(string text)
    {
        if (string.IsNullOrEmpty(text))
            return text;

        var builder = new StringBuilder(text.Length);
        var dropNextSpace = false;
        for (var index = 0; index < text.Length; index++)
        {
            var current = text[index];
            var codePoint = (int)current;
            var length = 1;
            if (char.IsHighSurrogate(current) && index + 1 < text.Length && char.IsLowSurrogate(text[index + 1]))
            {
                codePoint = char.ConvertToUtf32(current, text[index + 1]);
                length = 2;
            }
            if (IsEmoji(codePoint))
            {
                dropNextSpace = true;
                index += length - 1;
                continue;
            }
            if (codePoint is 0xFE0E or 0xFE0F or 0x200D or 0x20E3 || codePoint is >= 0xE0020 and <= 0xE007F)
            {
                index += length - 1;
                continue;
            }
            if (dropNextSpace && current == ' ')
            {
                dropNextSpace = false;
                index += length - 1;
                continue;
            }
            dropNextSpace = false;
            builder.Append(text, index, length);
            index += length - 1;
        }
        return builder.ToString();
    }

    private static bool IsEmoji(int codePoint) => codePoint switch
    {
        >= 0x1F000 and <= 0x1FAFF => true,
        >= 0x2300 and <= 0x23FF => true,
        >= 0x2600 and <= 0x27BF => true,
        >= 0x2B00 and <= 0x2BFF => true,
        0x2122 or 0x2139 or 0x3030 or 0x303D or 0x3297 or 0x3299 => true,
        _ => false
    };

    private static WpfInline CreateLink(
        ContainerInline? content,
        string? url,
        ICommand? linkCommand,
        RenderState state,
        int depth,
        string? fallbackText = null)
    {
        var isSafe = Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && uri.Scheme is "http" or "https";
        Span span = isSafe && linkCommand is not null
            ? new Hyperlink { Command = linkCommand, CommandParameter = uri!.AbsoluteUri }
            : new Span();
        if (span is Hyperlink hyperlink)
            hyperlink.SetResourceReference(TextElement.ForegroundProperty, "LauncherAccentBrush");

        if (content is not null)
            AddInlines(span.Inlines, content, linkCommand, state, depth + 1);
        else if (!string.IsNullOrEmpty(fallbackText))
            span.Inlines.Add(new Run(fallbackText));
        return span;
    }

    private static void CheckDepth(int depth)
    {
        if (depth > MaximumRenderDepth)
            throw new InvalidOperationException();
    }

    private sealed record RenderState(ICommand? CopyCodeCommand);
}
