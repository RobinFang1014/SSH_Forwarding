using System.Text;

namespace BIOSForwardManager.Terminal;

/// <summary>
/// 終端機文字選取。位置用「絕對行號」（見 <see cref="TerminalBuffer.FirstLineNumber"/>）記錄，而非螢幕列號，
/// 因此捲動畫面或有新輸出時，選取仍對應到同一段內容。純邏輯，不依賴 WPF UI。
/// </summary>
public class TerminalSelection
{
    private (long Line, int Col) _anchor, _head;

    public bool HasSelection { get; private set; }

    /// <summary>按下滑鼠：記錄起點（尚未形成選取）。</summary>
    public void Begin(long line, int col)
    {
        _anchor = _head = (line, col);
        HasSelection = false;
    }

    /// <summary>拖曳：更新終點，離開起點那一格後才形成選取。</summary>
    public void Extend(long line, int col)
    {
        _head = (line, col);
        if (_head != _anchor) HasSelection = true;
    }

    public void Clear() => HasSelection = false;

    /// <summary>取得該行被選取的欄範圍（含端點）；未選取回傳 false。</summary>
    public bool TryGetColumns(long line, int cols, out int start, out int end)
    {
        start = end = 0;
        if (!HasSelection) return false;
        var (from, to) = Ordered();
        if (line < from.Line || line > to.Line) return false;
        start = line == from.Line ? from.Col : 0;
        end = Math.Min(line == to.Line ? to.Col : cols - 1, cols - 1);
        return start <= end;
    }

    /// <summary>
    /// 取出選取文字：自動換行的長行接回同一行，真正的行尾去掉補白並加上換行。
    /// 已超出 scrollback 上限而被捨棄的行會略過。
    /// </summary>
    public string GetText(TerminalBuffer buffer)
    {
        if (!HasSelection) return "";
        var (from, to) = Ordered();
        long first = Math.Max(from.Line, buffer.FirstLineNumber);
        long last = Math.Min(to.Line, buffer.FirstLineNumber + buffer.LineCount - 1);

        var text = new StringBuilder();
        for (long line = first; line <= last; line++)
        {
            var row = new StringBuilder();
            if (TryGetColumns(line, buffer.Cols, out int start, out int end))
                for (int c = start; c <= end; c++) row.Append(buffer.GetLineCell(line, c).Ch);

            if (line == last)
            {
                text.Append(row.ToString().TrimEnd(' '));
            }
            else if (buffer.IsLineWrapped(line))
            {
                text.Append(row);
            }
            else
            {
                text.Append(row.ToString().TrimEnd(' ')).Append("\r\n");
            }
        }
        return text.ToString();
    }

    private ((long Line, int Col) From, (long Line, int Col) To) Ordered()
        => _anchor.CompareTo(_head) <= 0 ? (_anchor, _head) : (_head, _anchor);
}
