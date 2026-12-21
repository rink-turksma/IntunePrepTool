using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace IntunePrepTool.App.UI;

/// <summary>Plain PowerShell source with presentation-only RichEdit formatting.</summary>
internal sealed class PowerShellCodeBox : RichTextBox
{
    internal static readonly Color Canvas = Color.FromArgb(22, 32, 48);
    internal static readonly Color Plain = Color.FromArgb(227, 233, 242);
    private static readonly Color[] Colors =
    [
        Color.FromArgb(135, 192, 143), // comments
        Color.FromArgb(255, 195, 143), // strings
        Color.FromArgb(120, 213, 255), // variables
        Color.FromArgb(218, 164, 255), // keywords
        Color.FromArgb(255, 225, 139), // commands
        Color.FromArgb(141, 213, 207), // parameters
        Color.FromArgb(176, 215, 161)  // numbers
    ];

    private const string Variable = @"\$(?:\{[^}\r\n]+\}|[\w:?]+)";
    private static readonly Regex Tokens = new(
        @"(<#[\s\S]*?(?:#>|\z)|#[^\r\n]*)" +
        @"|(@""\r?\n[\s\S]*?(?:^""@|\z)|@'\r?\n[\s\S]*?(?:^'@|\z)|""(?:`[\s\S]|""""|[^""`])*""?|'(?:''|[^'])*'?)" +
        "|(" + Variable + ")" +
        @"|\b(if|else|elseif|foreach|in|for|while|do|until|switch|break|continue|return|exit|throw|try|catch|finally|function|filter|param|begin|process|end|class|enum|using|default|trap|workflow)\b" +
        @"|\b([a-z]\w*-[a-z][\w-]*)\b|(?<!\w)(-[a-z]\w*)|\b(0x[\da-f]+|\d+(?:\.\d+)?)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Multiline, TimeSpan.FromMilliseconds(100));

    private readonly System.Windows.Forms.Timer _delay = new() { Interval = 165 };
    private bool _formatting;

    public PowerShellCodeBox()
    {
        Multiline = true;
        AcceptsTab = true;
        WordWrap = false;
        DetectUrls = false;
        MaxLength = int.MaxValue;
        BorderStyle = BorderStyle.None;
        ScrollBars = RichTextBoxScrollBars.Both;
        BackColor = Canvas;
        ForeColor = Plain;
        _delay.Tick += (_, _) => Highlight();
    }

    internal bool TryInsertLiteral(string layout, Keys keys)
    {
        if (ReadOnly || layout is not ("00020409" or "00000409")) return false;
        char? literal = keys switch
        {
            Keys.OemQuotes | Keys.Shift => '"',
            Keys.OemQuotes => '\'',
            Keys.Oemtilde => '`',
            Keys.Oemtilde | Keys.Shift => '~',
            Keys.D6 | Keys.Shift => '^',
            _ => null
        };
        if (literal is null) return false;
        SelectedText = literal.Value.ToString();
        ScrollToCaret();
        return true;
    }

    public override bool PreProcessMessage(ref Message msg)
    {
        // Handle US-International dead keys before TranslateMessage can start composition.
        if (!ReadOnly && msg.Msg == 0x100 && (ModifierKeys & (Keys.Alt | Keys.Control)) == 0)
        {
            var key = (Keys)msg.WParam.ToInt32();
            if (key is Keys.OemQuotes or Keys.Oemtilde or Keys.D6)
            {
                var layout = new StringBuilder(9);
                if (GetKeyboardLayoutNameW(layout) && TryInsertLiteral(layout.ToString(), key | ModifierKeys))
                    return true;
            }
        }
        return base.PreProcessMessage(ref msg);
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (!ReadOnly && keyData is (Keys.Control | Keys.V) or (Keys.Shift | Keys.Insert))
        {
            Paste(DataFormats.GetFormat(DataFormats.UnicodeText));
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        if (TextLength > 0) _delay.Start();
    }

    protected override void OnTextChanged(EventArgs e)
    {
        if (_formatting) return;
        base.OnTextChanged(e);
        _delay.Stop();
        if (IsHandleCreated) _delay.Start();
    }

    internal void Highlight()
    {
        _delay.Stop();
        if (!IsHandleCreated || IsDisposed || _formatting || TextLength == 0) return;
        var source = Text;
        int start = SelectionStart, length = SelectionLength;
        var scroll = new Point();
        SendMessageW(Handle, 0x04DD, 0, ref scroll); // EM_GETSCROLLPOS
        var doc = Document();
        if (doc is null) return;
        _formatting = true;
        try
        {
            doc.Freeze(out _);
            doc.Undo(-9999995, out _); // tomSuspend
            SelectAll();
            SelectionColor = Plain;
            int count = 0;
            foreach (Match token in Tokens.Matches(source))
            {
                if (++count > 6000) break;
                for (int i = 1; i < token.Groups.Count; i++)
                {
                    if (!token.Groups[i].Success) continue;
                    Select(token.Index, token.Length);
                    SelectionColor = Colors[i - 1];
                    break;
                }
            }
        }
        catch (RegexMatchTimeoutException) { /* Editing stays available for unusual or very large input. */ }
        finally
        {
            Select(start, length);
            doc.Undo(-9999994, out _); // tomResume
            doc.Unfreeze(out _);
            SendMessageW(Handle, 0x04DE, 0, ref scroll); // EM_SETSCROLLPOS
            _formatting = false;
        }
    }

    private ITextDocument? Document()
    {
        SendMessageW(Handle, 0x043C, 0, out nint unknown); // EM_GETOLEINTERFACE
        if (unknown == 0) return null;
        try { return Marshal.GetObjectForIUnknown(unknown) as ITextDocument; }
        finally { Marshal.Release(unknown); }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _delay.Dispose();
        base.Dispose(disposing);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool GetKeyboardLayoutNameW(StringBuilder name);

    [DllImport("user32.dll")]
    private static extern nint SendMessageW(nint window, int message, nint wParam, out nint value);

    [DllImport("user32.dll")]
    private static extern nint SendMessageW(nint window, int message, nint wParam, ref Point point);

    // RichEdit TOM v1. Keep the native dual-interface slot order up to Undo.
    [ComImport, Guid("8CC497C0-A1DF-11CE-8098-00AA0047BE5D"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface ITextDocument
    {
        void GetName(); void GetSelection(); void GetStoryCount(); void GetStoryRanges();
        void GetSaved(); void SetSaved(); void GetDefaultTabStop(); void SetDefaultTabStop();
        void New(); void Open(); void Save();
        void Freeze(out int count);
        void Unfreeze(out int count);
        void BeginEditCollection(); void EndEditCollection();
        void Undo(int action, out int count);
    }
}
