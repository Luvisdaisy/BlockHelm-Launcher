using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using Launcher.App.Controls;
using Launcher.App.Resources;
using Markdig.Syntax;

namespace Launcher.Tests.Controls.Common;

public sealed class MarkdownViewTests
{
    [Fact]
    public void SupportedMarkdownRendersAsNativeWpfElements()
    {
        RunOnStaThread(() =>
        {
            var command = new RecordingCommand();
            var view = new MarkdownView
            {
                LinkCommand = command,
                Markdown = """
                    # Release 1.0

                    Paragraph with **bold**, *italic*, ~~removed~~, and `code`.

                    - First
                      - Nested
                    3. Ordered

                    > Important note

                    ```text
                    BlockHelm
                    ```

                    ---

                    [Project](https://example.com/releases)
                    """
            };

            var elements = view.RenderedElements;
            var firstHeading = Assert.IsType<TextBlock>(elements[0]);
            Assert.Equal(24, firstHeading.FontSize);
            Assert.Contains("Release 1.0", ReadText(firstHeading), StringComparison.Ordinal);
            Assert.Contains(elements, element => element is StackPanel);
            Assert.True(CountElements<Border>(elements) >= 3);
            Assert.Contains("3.", string.Concat(elements.Select(ReadText)), StringComparison.Ordinal);

            var hyperlink = Assert.Single(FindInlines<Hyperlink>(elements));
            Assert.Same(command, hyperlink.Command);
            Assert.Equal("https://example.com/releases", hyperlink.CommandParameter);
            Assert.Contains(FindInlines<Run>(elements), run => run.Text == "code");
        });
    }

    [Fact]
    public void HtmlImagesAndUnsafeLinksDoNotCreateExecutableOrRemoteContent()
    {
        RunOnStaThread(() =>
        {
            var view = new MarkdownView
            {
                LinkCommand = new RecordingCommand(),
                Markdown = "# <script>alert(1)</script>\n\n![Remote logo](https://example.com/logo.png)\n\n[Local](file:///C:/test.txt)"
            };

            var text = string.Concat(view.RenderedElements.Select(ReadText));
            Assert.Contains("<script>alert(1)</script>", text, StringComparison.Ordinal);
            Assert.Contains("Remote logo", text, StringComparison.Ordinal);
            Assert.Contains("Local", text, StringComparison.Ordinal);
            Assert.Empty(FindInlines<Hyperlink>(view.RenderedElements));
            Assert.Equal(0, CountElements<Image>(view.RenderedElements));
        });
    }

    [Fact]
    public void AdjacentListItemsUseCompactVerticalSpacing()
    {
        RunOnStaThread(() =>
        {
            var view = new MarkdownView { Markdown = "- First\n- Second" };

            var list = Assert.IsType<StackPanel>(Assert.Single(view.RenderedElements));
            var rows = list.Children.Cast<UIElement>().Select(Assert.IsType<Grid>).ToArray();
            Assert.Equal(2, rows.Length);
            Assert.All(rows, row => Assert.Equal(3, row.Margin.Bottom));

            foreach (var row in rows)
            {
                var content = Assert.IsType<StackPanel>(row.Children[1]);
                var paragraph = Assert.IsType<TextBlock>(Assert.Single(content.Children));
                Assert.Equal(0, paragraph.Margin.Bottom);
            }
        });
    }

    [Fact]
    public void ReleaseNotesRetainCharacterLimitAndLongListsRenderCompletely()
    {
        RunOnStaThread(() =>
        {
            var oversized = new MarkdownView
            {
                Markdown = "# Release\n\n" + new string('a', MarkdownView.MaximumMarkdownCharacters + 100)
            };
            Assert.Contains(
                oversized.RenderedElements,
                element => ReadText(element).Contains(Strings.Markdown_ContentTruncated, StringComparison.Ordinal));

            var manyItems = new MarkdownView
            {
                Markdown = "# Release\n\n" + string.Join('\n', Enumerable.Range(1, 500).Select(index => $"- Item {index}"))
            };
            Assert.Contains("Item 500", ReadText(manyItems.RenderedElements[^1]));
            var chat = new MarkdownView { Incremental = true, Markdown = oversized.Markdown + "end" };
            Assert.EndsWith("end", ReadText(chat.RenderedElements[^1]));
        });
    }

    [Fact]
    public void AppendingInlineMarkupKeepsTheTailElementAndReformatsItsContent()
    {
        RunOnStaThread(() =>
        {
            var view = new MarkdownView { Incremental = true, Markdown = "# Ti" };
            var title = Assert.Single(view.RenderedElements);
            view.Markdown += "tle\n\nHello **wor";
            Assert.Same(title, view.RenderedElements[0]);
            var paragraph = view.RenderedElements[1];
            view.Markdown += "ld**";
            Assert.Same(paragraph, view.RenderedElements[1]);
            Assert.Equal("Hello world", ReadText(paragraph));
            Assert.Equal(FontWeights.SemiBold, Assert.Single(FindInlines<Span>([paragraph])).FontWeight);
        });
    }

    [Fact]
    public void StreamingReusesPrefixCodeAndTableAndResetsForRecycledMessages()
    {
        RunOnStaThread(() =>
        {
            var view = new MarkdownView { Incremental = true, CopyCodeCommand = new RecordingCommand(),
                Markdown = "# Title\n\n```cs\nfirst" };
            var heading = view.RenderedElements[0];
            var code = Assert.IsType<Border>(view.RenderedElements[1]);
            view.Markdown += " line\n```\n\n| Name | Value |\n| --- | --- |\n| A | 1 |\n| B |";
            Assert.Same(heading, view.RenderedElements[0]);
            Assert.Same(code, view.RenderedElements[1]);
            var panel = Assert.IsType<DockPanel>(code.Child);
            Assert.Equal("first line", Assert.IsType<Button>(panel.Children[0]).CommandParameter);
            var table = Assert.IsType<Border>(view.RenderedElements[2]);
            var cell = Assert.IsType<Grid>(table.Child).Children[0];
            view.Markdown += " 2 |\n\nDone";
            Assert.Same(code, view.RenderedElements[1]);
            Assert.Same(table, view.RenderedElements[2]);
            Assert.Same(cell, Assert.IsType<Grid>(table.Child).Children[0]);
            Assert.Contains("B2", ReadText(table));
            Assert.Equal("Done", ReadText(view.RenderedElements[^1]));
            view.Markdown = "Replacement";
            Assert.Equal("Replacement", ReadText(Assert.Single(view.RenderedElements)));
        });
    }

    [Fact]
    public void IncrementalParsingSkipsCompletedBlocksAndMatchesWholeDocumentAcrossChunkBoundaries()
    {
        RunOnStaThread(() =>
        {
            var parsed = new List<string>();
            var view = new MarkdownView(source =>
            {
                parsed.Add(source);
                return Markdig.Markdown.Parse(source);
            }) { Incremental = true, Markdown = "# Completed\n\nTail" };
            view.Markdown += " text";
            Assert.Equal("Tail text", parsed.Last());

            const string response = """
                # Version

                Summary with **bold** and a list:

                - Item one
                - Item two

                | Name | Type |
                | --- | --- |
                | Foo | Mod |
                | Bar | API |

                ```text
                line 1

                line 2
                ```

                Done
                """;
            var incremental = new MarkdownView { Incremental = true };
            foreach (var c in response)
                incremental.Markdown += c;
            var expected = new MarkdownView { Markdown = response };
            Assert.Equal(expected.RenderedElements.Select(ReadText), incremental.RenderedElements.Select(ReadText));
        });
    }

    [Fact]
    public void PipeTablesRenderAsAlignedGridWithoutRawPipes()
    {
        RunOnStaThread(() =>
        {
            var view = new MarkdownView
            {
                Markdown = """
                    | 模组 | 理由 | 备注 |
                    |------|:----:|-----:|
                    | Sodium | 钠 - 核心渲染加速 | 性能基石 |
                    | Lithium | 锂 - 服务器端优化 | 防卡顿 |
                    """
            };

            var table = Assert.Single(view.RenderedElements);
            var border = Assert.IsType<Border>(table);
            var grid = Assert.IsType<Grid>(border.Child);
            Assert.Equal(3, grid.ColumnDefinitions.Count);
            Assert.Equal(3, grid.RowDefinitions.Count);
            Assert.Equal(9, grid.Children.Count);
            var text = ReadText(table);
            Assert.Contains("Sodium", text, StringComparison.Ordinal);
            Assert.Contains("性能基石", text, StringComparison.Ordinal);
            Assert.DoesNotContain("|", text, StringComparison.Ordinal);
            Assert.DoesNotContain("------", text, StringComparison.Ordinal);

            var headerCell = Assert.IsType<Border>(grid.Children[0]);
            var headerText = Assert.IsType<TextBlock>(Assert.IsType<StackPanel>(headerCell.Child).Children[0]);
            Assert.Equal(FontWeights.SemiBold, headerText.FontWeight);
            var reasonCell = Assert.IsType<Border>(grid.Children[4]);
            var reasonText = Assert.IsType<TextBlock>(Assert.IsType<StackPanel>(reasonCell.Child).Children[0]);
            Assert.Equal(TextAlignment.Center, reasonText.TextAlignment);
            var noteCell = Assert.IsType<Border>(grid.Children[2]);
            var noteText = Assert.IsType<TextBlock>(Assert.IsType<StackPanel>(noteCell.Child).Children[0]);
            Assert.Equal(TextAlignment.Right, noteText.TextAlignment);
        });
    }

    [Fact]
    public void EmojiDecorationsAreStrippedAndListsUseReadableMarkers()
    {
        RunOnStaThread(() =>
        {
            var view = new MarkdownView
            {
                Markdown = """
                    ## 📋 完整流程步骤

                    ### 1️⃣ **查询基础版本**（`get_latest_versions`）

                    - 获取稳定版 Fabric Loader 🚀
                    """
            };

            var text = string.Concat(view.RenderedElements.Select(ReadText));
            Assert.Contains("完整流程步骤", text, StringComparison.Ordinal);
            Assert.Contains("1 查询基础版本", text, StringComparison.Ordinal);
            Assert.Contains("获取稳定版 Fabric Loader", text, StringComparison.Ordinal);
            Assert.DoesNotContain("📋", text, StringComparison.Ordinal);
            Assert.DoesNotContain("🚀", text, StringComparison.Ordinal);
            Assert.DoesNotContain("\uFE0F", text, StringComparison.Ordinal);
            Assert.DoesNotContain("\u20E3", text, StringComparison.Ordinal);

            var list = Assert.IsType<StackPanel>(view.RenderedElements[^1]);
            var row = Assert.IsType<Grid>(Assert.Single(list.Children));
            var marker = Assert.IsType<TextBlock>(row.Children[0]);
            Assert.Equal("•", marker.Text);
        });
    }

    [Fact]
    public void TaskListsAndBareLinksRenderWithoutRawMarkup()
    {
        RunOnStaThread(() =>
        {
            var view = new MarkdownView
            {
                LinkCommand = new RecordingCommand(),
                Markdown = "- [x] 已经检查\n- [ ] 还没有检查\n\n访问 https://example.com/docs 查看说明"
            };

            var text = string.Concat(view.RenderedElements.Select(ReadText));
            Assert.Contains("[x] 已经检查", text, StringComparison.Ordinal);
            Assert.Contains("[ ] 还没有检查", text, StringComparison.Ordinal);
            var link = Assert.Single(FindInlines<Hyperlink>(view.RenderedElements));
            Assert.Equal("https://example.com/docs", link.CommandParameter);
        });
    }

    [Fact]
    public void RendererFailureFallsBackToPlainText()
    {
        RunOnStaThread(() =>
        {
            var view = new MarkdownView(_ => throw new InvalidOperationException("test failure"))
            {
                Markdown = "# Safe fallback"
            };

            Assert.Contains("# Safe fallback", string.Concat(view.RenderedElements.Select(ReadText)), StringComparison.Ordinal);
        });
    }

    private static IEnumerable<T> FindInlines<T>(IEnumerable<UIElement> elements) where T : Inline
    {
        foreach (var textBlock in FindElements<TextBlock>(elements))
        {
            foreach (var inline in FindInlines<T>(textBlock.Inlines))
                yield return inline;
        }
    }

    private static IEnumerable<T> FindInlines<T>(InlineCollection inlines) where T : Inline
    {
        foreach (Inline inline in inlines)
        {
            if (inline is T match)
                yield return match;
            if (inline is Span span)
            {
                foreach (var child in FindInlines<T>(span.Inlines))
                    yield return child;
            }
        }
    }

    private static int CountElements<T>(IEnumerable<UIElement> elements) where T : UIElement =>
        FindElements<T>(elements).Count();

    private static IEnumerable<T> FindElements<T>(IEnumerable<UIElement> elements) where T : UIElement
    {
        foreach (var element in elements)
        {
            if (element is T match)
                yield return match;
            foreach (var child in GetChildren(element))
            {
                foreach (var matchChild in FindElements<T>([child]))
                    yield return matchChild;
            }
        }
    }

    private static IEnumerable<UIElement> GetChildren(UIElement element)
    {
        if (element is Panel panel)
        {
            foreach (UIElement child in panel.Children)
                yield return child;
        }
        else if (element is Border { Child: UIElement child })
        {
            yield return child;
        }
    }

    private static string ReadText(UIElement element)
    {
        if (element is TextBlock textBlock)
            return string.Concat(textBlock.Inlines.Cast<Inline>().Select(ReadInline));
        return string.Concat(GetChildren(element).Select(ReadText));
    }

    private static string ReadInline(Inline inline) => inline switch
    {
        Run run => run.Text,
        LineBreak => "\n",
        Span span => string.Concat(span.Inlines.Cast<Inline>().Select(ReadInline)),
        _ => string.Empty
    };

    private static void RunOnStaThread(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception exception)
            {
                failure = exception;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null)
            ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private sealed class RecordingCommand : ICommand
    {
        public event EventHandler? CanExecuteChanged
        {
            add { }
            remove { }
        }

        public bool CanExecute(object? parameter) => true;

        public void Execute(object? parameter)
        {
        }
    }
}
