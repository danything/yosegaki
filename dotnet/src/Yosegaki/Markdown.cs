using System.Text.RegularExpressions;
using Markdig;
using Markdig.Extensions.EmphasisExtras;
using Markdig.Extensions.Tables;
using Markdig.Extensions.TaskLists;
using Markdig.Renderers;
using Markdig.Renderers.Html;
using Markdig.Renderers.Html.Inlines;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace Yosegaki;

/// <summary>
/// Markdown を、埋め込み先に安全に差せる HTML にする (src/lib/server/markdown.ts)。
/// Markdig で GFM (表・タスクリスト・取り消し線・自動リンク・改行は &lt;br&gt;) を描き、
/// marked と同じ形になるよう描き方をいくつか差し替えてから <see cref="Sanitizer"/> に通す
/// </summary>
public sealed partial class Markdown
{
    readonly MarkdownPipeline pipeline;
    readonly Sanitizer sanitizer;

    public Markdown(Settings settings)
    {
        pipeline = new MarkdownPipelineBuilder()
            .UsePipeTables()
            .UseTaskLists()
            // marked の GFM は ~一本~ も取り消し線にする。Markdig では下付きの扱いなので、描くときに del にする
            .UseEmphasisExtras(EmphasisExtraOptions.Strikethrough | EmphasisExtraOptions.Subscript)
            .UseAutoLinks()
            .UseSoftlineBreakAsHardlineBreak()
            .Build();
        sanitizer = new Sanitizer(settings.AllowImages);
    }

    public string Render(string md)
    {
        using var writer = new StringWriter();
        var renderer = new HtmlRenderer(writer);
        pipeline.Setup(renderer);
        renderer.ObjectRenderers.ReplaceOrAdd<ListRenderer>(new MarkedListRenderer());
        renderer.ObjectRenderers.ReplaceOrAdd<HtmlTableRenderer>(new MarkedTableRenderer());
        renderer.ObjectRenderers.ReplaceOrAdd<LineBreakInlineRenderer>(new MarkedLineBreakRenderer());
        renderer.ObjectRenderers.ReplaceOrAdd<HtmlTaskListRenderer>(new MarkedTaskListRenderer());
        if (renderer.ObjectRenderers.FindExact<EmphasisInlineRenderer>() is { } emphasis)
        {
            var inner = emphasis.GetTag;
            emphasis.GetTag = e => e.DelimiterChar == '~' ? "del" : inner(e);
        }
        var document = Markdig.Markdown.Parse(md, pipeline);
        // GFM の表では、コードの中でも \| は | になる (marked と同じ)。Markdig は \ を残す
        foreach (var code in document.Descendants<TableCell>().SelectMany(c => c.Descendants<CodeInline>()))
            code.Content = code.Content.Replace("\\|", "|", StringComparison.Ordinal);
        renderer.Render(document);
        writer.Flush();
        return Http.JsTrim(sanitizer.Sanitize(writer.ToString()));
    }

    [GeneratedRegex(@"<a\s")]
    private static partial Regex LinkTag();

    /// <summary>承認待ちの判定に使う。自動リンクも含めて数える</summary>
    public static int CountLinks(string html) => LinkTag().Count(html);

    /// <summary>
    /// marked の並べ方: 詰まった項目は &lt;li&gt;文字&lt;ul&gt;…、空いた項目は &lt;li&gt;&lt;p&gt;…&lt;/p&gt;\n&lt;/li&gt;
    /// </summary>
    sealed class MarkedListRenderer : HtmlObjectRenderer<ListBlock>
    {
        protected override void Write(HtmlRenderer renderer, ListBlock list)
        {
            // 詰まった項目の中の入れ子は、項目の文字のすぐ後ろに続ける (<li>b<ul>)
            if (list.Parent is not ListItemBlock { Parent: ListBlock { IsLoose: false } }) renderer.EnsureLine();
            renderer.Write(list.IsOrdered ? "<ol>" : "<ul>").WriteLine();
            foreach (var item in list.OfType<ListItemBlock>())
            {
                renderer.Write("<li>");
                var implicitParagraph = renderer.ImplicitParagraph;
                renderer.ImplicitParagraph = !list.IsLoose;
                foreach (var block in item)
                {
                    if (!list.IsLoose && block is ParagraphBlock p)
                    {
                        renderer.WriteLeafInline(p);
                        continue;
                    }
                    renderer.Write(block);
                }
                renderer.ImplicitParagraph = implicitParagraph;
                renderer.Write("</li>").WriteLine();
            }
            renderer.Write(list.IsOrdered ? "</ol>" : "</ul>").WriteLine();
        }
    }

    /// <summary>marked の表: 揃えは align 属性、tbody は空行無しで続ける</summary>
    sealed class MarkedTableRenderer : HtmlObjectRenderer<Table>
    {
        protected override void Write(HtmlRenderer renderer, Table table)
        {
            renderer.EnsureLine();
            renderer.Write("<table>").WriteLine();
            var rows = table.OfType<TableRow>().ToList();
            var header = rows.Where(r => r.IsHeader).ToList();
            var body = rows.Where(r => !r.IsHeader).ToList();
            if (header.Count > 0)
            {
                renderer.Write("<thead>").WriteLine();
                foreach (var row in header) Row(renderer, table, row, "th");
                renderer.Write("</thead>").WriteLine();
            }
            if (body.Count > 0)
            {
                renderer.Write("<tbody>");
                foreach (var row in body) Row(renderer, table, row, "td");
                renderer.Write("</tbody>");
            }
            renderer.Write("</table>").WriteLine();
        }

        static void Row(HtmlRenderer renderer, Table table, TableRow row, string tag)
        {
            renderer.Write("<tr>").WriteLine();
            for (var i = 0; i < row.Count; i++)
            {
                var cell = (TableCell)row[i];
                var column = cell.ColumnIndex >= 0 ? cell.ColumnIndex : i;
                var align = column < table.ColumnDefinitions.Count ? table.ColumnDefinitions[column].Alignment : null;
                renderer.Write('<').Write(tag);
                if (align is { } a)
                    renderer.Write(" align=\"").Write(a switch { TableColumnAlign.Left => "left", TableColumnAlign.Center => "center", _ => "right" }).Write('"');
                renderer.Write('>');
                var implicitParagraph = renderer.ImplicitParagraph;
                renderer.ImplicitParagraph = true;
                renderer.Write(cell);
                renderer.ImplicitParagraph = implicitParagraph;
                renderer.Write("</").Write(tag).Write('>').WriteLine();
            }
            renderer.Write("</tr>").WriteLine();
        }
    }

    /// <summary>marked (breaks: true) は段落の中の改行を全部 &lt;br&gt; にし、後ろに改行を足さない</summary>
    sealed class MarkedLineBreakRenderer : HtmlObjectRenderer<LineBreakInline>
    {
        protected override void Write(HtmlRenderer renderer, LineBreakInline obj) =>
            renderer.Write("<br>");
    }

    /// <summary>marked のタスクリストの印 (checked="" disabled="" type="checkbox")。後ろに空白を 1 つ置く</summary>
    sealed class MarkedTaskListRenderer : HtmlObjectRenderer<TaskList>
    {
        protected override void Write(HtmlRenderer renderer, TaskList obj) =>
            renderer.Write(obj.Checked ? "<input checked=\"\" disabled=\"\" type=\"checkbox\">" : "<input disabled=\"\" type=\"checkbox\">");
    }
}
