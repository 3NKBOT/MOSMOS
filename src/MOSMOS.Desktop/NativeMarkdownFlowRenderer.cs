using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using MOSMOS.Core.Rendering;
using WpfTable = System.Windows.Documents.Table;
using WpfTableCell = System.Windows.Documents.TableCell;
using WpfTableColumn = System.Windows.Documents.TableColumn;
using WpfTableRow = System.Windows.Documents.TableRow;
using WpfTableRowGroup = System.Windows.Documents.TableRowGroup;
using MdTable = Markdig.Extensions.Tables.Table;
using MdTableCell = Markdig.Extensions.Tables.TableCell;
using MdTableRow = Markdig.Extensions.Tables.TableRow;

namespace MOSMOS.Desktop;

/// <summary>
/// Renders Markdig AST blocks directly into native WPF <see cref="FlowDocument"/> blocks
/// (headers, lists, tables, blockquotes, horizontal rules, links, formatting, and inline code)
/// without any WebView2 HWND airspace issues.
/// </summary>
internal static class NativeMarkdownFlowRenderer
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UseAdvancedExtensions()
        .UseEmojiAndSmiley()
        .DisableHtml()
        .Build();

    public static void AppendMarkdownBlocks(
        BlockCollection target,
        string markdown,
        double lineHeight,
        Brush foreground,
        Action<InlineCollection, string> addCodeOrPathInline)
    {
        if (string.IsNullOrWhiteSpace(markdown))
        {
            return;
        }

        var prepared = StreamingMarkdownBuffer.PrepareForStreaming(markdown);
        var document = Markdown.Parse(prepared, Pipeline);

        foreach (var block in document)
        {
            AppendBlock(target, block, lineHeight, foreground, addCodeOrPathInline);
        }
    }

    private static void AppendBlock(
        BlockCollection target,
        Markdig.Syntax.Block block,
        double lineHeight,
        Brush foreground,
        Action<InlineCollection, string> addCodeOrPathInline)
    {
        switch (block)
        {
            case HeadingBlock heading:
            {
                var p = new Paragraph
                {
                    Margin = new Thickness(0, target.Count > 0 ? 12 : 0, 0, 4),
                    FontWeight = FontWeights.SemiBold,
                    FontSize = heading.Level switch
                    {
                        1 => 24,
                        2 => 20,
                        3 => 18,
                        4 => 16.5,
                        5 => 15.5,
                        _ => 15,
                    },
                };
                if (!double.IsNaN(lineHeight))
                {
                    p.LineHeight = lineHeight;
                }
                AppendInlines(p.Inlines, heading.Inline, addCodeOrPathInline);
                target.Add(p);
                break;
            }
            case ParagraphBlock paragraphBlock:
            {
                var p = new Paragraph
                {
                    Margin = new Thickness(0, target.Count > 0 ? 6 : 0, 0, 0),
                };
                if (!double.IsNaN(lineHeight))
                {
                    p.LineHeight = lineHeight;
                }
                AppendInlines(p.Inlines, paragraphBlock.Inline, addCodeOrPathInline);
                target.Add(p);
                break;
            }
            case ListBlock listBlock:
            {
                var wpfList = new System.Windows.Documents.List
                {
                    Margin = new Thickness(0, target.Count > 0 ? 6 : 0, 0, 4),
                    Padding = new Thickness(32, 0, 0, 0),
                    MarkerOffset = 8,
                    MarkerStyle = listBlock.IsOrdered ? TextMarkerStyle.Decimal : TextMarkerStyle.Disc,
                };
                foreach (var item in listBlock.OfType<ListItemBlock>())
                {
                    var listItem = new ListItem();
                    foreach (var subBlock in item)
                    {
                        AppendBlock(listItem.Blocks, subBlock, lineHeight, foreground, addCodeOrPathInline);
                    }
                    wpfList.ListItems.Add(listItem);
                }
                target.Add(wpfList);
                break;
            }
            case QuoteBlock quoteBlock:
            {
                var section = new Section
                {
                    Margin = new Thickness(0, target.Count > 0 ? 8 : 0, 0, 4),
                    Padding = new Thickness(12, 2, 0, 2),
                    BorderBrush = new SolidColorBrush(Color.FromRgb(88, 166, 255)),
                    BorderThickness = new Thickness(3, 0, 0, 0),
                    Foreground = new SolidColorBrush(Color.FromRgb(156, 163, 175)),
                };
                foreach (var subBlock in quoteBlock)
                {
                    AppendBlock(section.Blocks, subBlock, lineHeight, foreground, addCodeOrPathInline);
                }
                target.Add(section);
                break;
            }
            case ThematicBreakBlock:
            {
                var sep = new Separator
                {
                    Margin = new Thickness(0, 8, 0, 8),
                    Background = new SolidColorBrush(Color.FromRgb(48, 54, 61)),
                };
                target.Add(new BlockUIContainer(sep));
                break;
            }
            case MdTable mdTable:
            {
                target.Add(BuildWpfTable(mdTable, lineHeight, addCodeOrPathInline));
                break;
            }
            case LeafBlock leaf when leaf.Inline is not null:
            {
                var p = new Paragraph { Margin = new Thickness(0, target.Count > 0 ? 6 : 0, 0, 0) };
                if (!double.IsNaN(lineHeight))
                {
                    p.LineHeight = lineHeight;
                }
                AppendInlines(p.Inlines, leaf.Inline, addCodeOrPathInline);
                target.Add(p);
                break;
            }
        }
    }

    private static WpfTable BuildWpfTable(
        MdTable mdTable,
        double lineHeight,
        Action<InlineCollection, string> addCodeOrPathInline)
    {
        var borderBrush = new SolidColorBrush(Color.FromRgb(48, 54, 61));
        var headerBg = new SolidColorBrush(Color.FromArgb(40, 255, 255, 255));
        var altBg = new SolidColorBrush(Color.FromArgb(14, 255, 255, 255));

        var table = new WpfTable
        {
            CellSpacing = 0,
            Margin = new Thickness(0, 8, 0, 8),
            BorderBrush = borderBrush,
            BorderThickness = new Thickness(1),
        };

        var colCount = mdTable.ColumnDefinitions.Count;
        for (var i = 0; i < colCount; i++)
        {
            table.Columns.Add(new WpfTableColumn());
        }

        var rowGroup = new WpfTableRowGroup();
        var bodyRowIndex = 0;

        foreach (var mdRow in mdTable.OfType<MdTableRow>())
        {
            var wpfRow = new WpfTableRow();
            if (mdRow.IsHeader)
            {
                wpfRow.Background = headerBg;
                wpfRow.FontWeight = FontWeights.SemiBold;
            }
            else if (bodyRowIndex++ % 2 == 1)
            {
                wpfRow.Background = altBg;
            }

            var cellIndex = 0;
            foreach (var mdCell in mdRow.OfType<MdTableCell>())
            {
                var wpfCell = new WpfTableCell
                {
                    BorderBrush = borderBrush,
                    BorderThickness = new Thickness(0, 0, 1, 1),
                    Padding = new Thickness(10, 6, 10, 6),
                };

                if (cellIndex < mdTable.ColumnDefinitions.Count)
                {
                    wpfCell.TextAlignment = mdTable.ColumnDefinitions[cellIndex].Alignment switch
                    {
                        TableColumnAlign.Center => TextAlignment.Center,
                        TableColumnAlign.Right => TextAlignment.Right,
                        _ => TextAlignment.Left,
                    };
                }

                foreach (var subBlock in mdCell)
                {
                    AppendBlock(wpfCell.Blocks, subBlock, lineHeight, Brushes.Transparent, addCodeOrPathInline);
                }

                wpfRow.Cells.Add(wpfCell);
                cellIndex++;
            }

            rowGroup.Rows.Add(wpfRow);
        }

        table.RowGroups.Add(rowGroup);
        return table;
    }

    private static void AppendInlines(
        InlineCollection target,
        ContainerInline? container,
        Action<InlineCollection, string> addCodeOrPathInline)
    {
        if (container is null)
        {
            return;
        }

        foreach (var inline in container)
        {
            switch (inline)
            {
                case LiteralInline literal:
                    target.Add(new Run(literal.Content.ToString()));
                    break;
                case CodeInline codeInline:
                    addCodeOrPathInline(target, $"`{codeInline.Content}`");
                    break;
                case EmphasisInline emphasis:
                {
                    Span span = emphasis.DelimiterChar == '~'
                        ? new Span { TextDecorations = TextDecorations.Strikethrough }
                        : emphasis.DelimiterCount >= 2
                            ? new Bold()
                            : new Italic();
                    AppendInlines(span.Inlines, emphasis, addCodeOrPathInline);
                    target.Add(span);
                    break;
                }
                case LinkInline link when !link.IsImage && !string.IsNullOrWhiteSpace(link.Url):
                {
                    var hyperlink = new Hyperlink();
                    if (Uri.TryCreate(link.Url, UriKind.Absolute, out var uri)
                        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
                    {
                        hyperlink.NavigateUri = uri;
                        hyperlink.RequestNavigate += (_, e) =>
                        {
                            try
                            {
                                Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
                            }
                            catch
                            {
                                // Ignore external browser launch errors.
                            }
                            e.Handled = true;
                        };
                    }
                    else
                    {
                        hyperlink.RequestNavigate += (_, e) =>
                        {
                            try
                            {
                                Process.Start(new ProcessStartInfo(link.Url) { UseShellExecute = true });
                            }
                            catch
                            {
                                // Ignore external application launch errors.
                            }
                            e.Handled = true;
                        };
                    }
                    AppendInlines(hyperlink.Inlines, link, addCodeOrPathInline);
                    target.Add(hyperlink);
                    break;
                }
                case LineBreakInline breakInline:
                    target.Add(breakInline.IsHard ? new LineBreak() : new Run(" "));
                    break;
                case ContainerInline childContainer:
                    AppendInlines(target, childContainer, addCodeOrPathInline);
                    break;
            }
        }
    }
}
