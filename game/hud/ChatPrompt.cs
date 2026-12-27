// The engine `messagemode`/`messagemode2`/`commandmode` chat prompt — anchored directly below the bottom-left
// ChatPanel (matching Xonotic / DarkPlaces Con_DrawNotifyRect) with full line editing (movable caret, word
// navigation, Delete, Ctrl+W/Ctrl+Backspace/Ctrl+U/Ctrl+K, Up/Down message history, Tab player-name completion,
// horizontal scroll, and Xonotic color-code preview). Typing "@" opens a list of the players over the line.
using System;
using System.Collections.Generic;
using Godot;
using VortexArena.Engine.Console;
using VortexArena.Game.Text;

namespace VortexArena.Game.Hud;

/// <summary>
/// The messagemode chat input line. Owned by the Shell (lives across matches); opened by <c>messagemode</c>
/// (T/Enter), <c>messagemode2</c> (Y), or <c>commandmode</c> (scoreboard Ctrl+T). Anchors directly beneath the
/// active <see cref="ChatPanel"/> via <see cref="AnchorProvider"/> so chat input and chat history sit together
/// in the bottom-left HUD area like Xonotic.
/// </summary>
public partial class ChatPrompt : Control
{
    /// <summary>True while the prompt is open (DP <c>key_dest == key_message</c>: movement/fire suppressed,
    /// <c>PHYS_INPUT_BUTTON_CHAT</c> raised).</summary>
    public static volatile bool IsOpen;

    /// <summary>Host-wired sink for the submitted command line ("say hello" / "say_team hello").</summary>
    public Action<string>? Submit { get; set; }

    /// <summary>Returns the screen-space anchor rectangle directly below the active <see cref="ChatPanel"/>.</summary>
    public Func<Vector2, Rect2>? AnchorProvider { get; set; }

    /// <summary>Returns live player display names for Tab completion.</summary>
    public Func<IReadOnlyList<string>>? PlayerNamesProvider { get; set; }

    /// <summary>Returns the local player's display name: left out of the <c>@</c> list, and colored as "you".</summary>
    public Func<string>? LocalNameProvider { get; set; }

    /// <summary>How long the player names are kept before they are asked for again while the prompt is open.</summary>
    private const float NamesLifetime = 0.5f;

    private readonly ChatMentionPicker _picker = new();
    private IReadOnlyList<string> _names = Array.Empty<string>();
    private string _localName = "";
    private float _namesAge;
    private bool _swallowEscape;   // the press closed the list; its release must not close the prompt

    private readonly ChatLineEditor _editor = new(ChatLineEditor.DefaultMaxLength);
    private bool _team;
    private bool _commandMode;
    private float _caretPhase;

    public override void _Ready()
    {
        SetAnchorsPreset(LayoutPreset.FullRect);
        MouseFilter = MouseFilterEnum.Ignore;
        Visible = false;
        ProcessMode = ProcessModeEnum.Always;
        SetProcess(false);
    }

    /// <summary>Open the prompt (QC/DP <c>messagemode</c> = public, <c>messagemode2</c> = team chat).</summary>
    public void Open(bool team) => Open(team, commandMode: false, prefill: "");

    /// <summary>Open the prompt for public chat, team chat, or raw <c>commandmode</c> with optional prefill.</summary>
    public void Open(bool team, bool commandMode, string prefill)
    {
        _team = team;
        _commandMode = commandMode;
        _editor.Reset(prefill);
        _caretPhase = 0f;
        _swallowEscape = false;
        _picker.Reset();
        RefreshNames();
        Visible = true;
        if (GetParent() is CanvasLayer chatLayer)
            VortexArena.Game.Client.CanvasLayerDetach.SetActive(chatLayer, true);
        IsOpen = true;
        SetProcess(true);
        QueueRedraw();
    }

    public void Close()
    {
        Visible = false;
        if (GetParent() is CanvasLayer chatLayer)
            VortexArena.Game.Client.CanvasLayerDetach.SetActive(chatLayer, false);
        IsOpen = false;
        _commandMode = false;
        _editor.Reset("");
        _picker.Reset();
        _swallowEscape = false;
        SetProcess(false);
    }

    private void RefreshNames()
    {
        _namesAge = 0f;
        _names = PlayerNamesProvider?.Invoke() ?? Array.Empty<string>();
        _localName = LocalNameProvider?.Invoke() ?? "";
        UpdatePicker();
    }

    // After every change of the text, the caret or the players. A raw command line has no mentions.
    private void UpdatePicker()
    {
        if (!_commandMode) _picker.Update(_editor.Text, _editor.Caret, _names, _localName);
    }

    /// <summary>Escape while the <c>@</c> list is open closes the list and keeps what was typed. A captured mouse hides
    /// the press, so the release does it when no press was seen. True when this Escape was the list's.</summary>
    private bool EscapeClosesPicker(InputEventKey key)
    {
        if (key.Pressed ? _picker.IsOpen : _picker.IsOpen && !_swallowEscape)
        {
            _picker.Dismiss();
            _swallowEscape = key.Pressed;
            QueueRedraw();
            return true;
        }
        if (!_swallowEscape) return false;
        if (!key.Pressed) _swallowEscape = false;
        else if (!key.Echo) { _swallowEscape = false; return false; }   // a new press: that release never came
        return true;
    }

    public override void _Process(double delta)
    {
        if (!Visible) return;
        using var _prof = VortexArena.Game.Client.FrameProfiler.Scope("chat");
        _caretPhase += (float)delta;
        _namesAge += (float)delta;
        if (_namesAge >= NamesLifetime) RefreshNames();
        QueueRedraw();
    }

    public override void _Input(InputEvent @event)
    {
        if (!Visible || @event is not InputEventKey key)
            return;

        if (VortexArena.Game.Console.ConsoleState.IsOpen)
            return;

        if (key.Keycode == Key.Escape && EscapeClosesPicker(key))
        {
            GetViewport().SetInputAsHandled();
            return;
        }
        if (!key.Pressed)
            return;

        // Escape cancels via Shell._UnhandledKeyInput release edge; backtick opens console over chat.
        if (key.Keycode is Key.Escape or Key.Quoteleft)
            return;

        GetViewport().SetInputAsHandled();
        _caretPhase = 0f;
        bool browses = !_picker.IsOpen && key.Keycode is Key.Up or Key.Down;
        HandleKey(key);
        if (!Visible) return;
        UpdatePicker();
        // An earlier message that ends in a name must not open the list: Up and Down would then be the list's.
        if (browses) _picker.Dismiss();
    }

    private void HandleKey(InputEventKey key)
    {
        switch (key.Keycode)
        {
            // While the @ list is open these keys are the list's.
            case Key.Up when _picker.IsOpen:
                _picker.Move(-1);
                QueueRedraw();
                return;

            case Key.Down when _picker.IsOpen:
                _picker.Move(1);
                QueueRedraw();
                return;

            case Key.Tab when _picker.IsOpen:
                _editor.SelectMentionCandidate(_picker.Candidates, _picker.Selected);
                QueueRedraw();
                return;

            case Key.Enter or Key.KpEnter when _picker.IsOpen && !_picker.IsComplete:
                // A name that no longer fits is not worth holding the message back for.
                if (key.Echo || _editor.SelectMentionCandidate(_picker.Candidates, _picker.Selected))
                {
                    QueueRedraw();
                    return;
                }
                goto case Key.Enter;

            case Key.Enter:
            case Key.KpEnter:
                if (key.Echo)
                    return;
                string text = _editor.Text.Trim();
                if (text.Length > 0)
                {
                    _editor.CommitHistory(text);
                    Submit?.Invoke(_commandMode ? text : (_team ? "say_team " : "say ") + text);
                }
                Close();
                return;

            case Key.Backspace:
                if (key.CtrlPressed) _editor.DeleteWordBack();
                else _editor.Backspace();
                QueueRedraw();
                return;

            case Key.Delete:
                _editor.Delete();
                QueueRedraw();
                return;

            case Key.Left:
                _editor.MoveLeft(key.CtrlPressed);
                QueueRedraw();
                return;

            case Key.Right:
                _editor.MoveRight(key.CtrlPressed);
                QueueRedraw();
                return;

            case Key.Home:
                _editor.Home();
                QueueRedraw();
                return;

            case Key.End:
                _editor.End();
                QueueRedraw();
                return;

            case Key.Up:
                _editor.HistoryPrev();
                QueueRedraw();
                return;

            case Key.Down:
                _editor.HistoryNext();
                QueueRedraw();
                return;

            case Key.Tab:
                _editor.TabComplete(PlayerNamesProvider?.Invoke());
                QueueRedraw();
                return;

            case Key.W when key.CtrlPressed:
                _editor.DeleteWordBack();
                QueueRedraw();
                return;

            case Key.U when key.CtrlPressed:
                _editor.ClearToStart();
                QueueRedraw();
                return;

            case Key.K when key.CtrlPressed:
                _editor.ClearToEnd();
                QueueRedraw();
                return;

            case Key.V when key.CtrlPressed:
                _editor.Insert(DisplayServer.ClipboardGet());
                QueueRedraw();
                return;

            case Key.C when key.CtrlPressed:
                if (_editor.Text.Length > 0)
                    DisplayServer.ClipboardSet(_editor.Text);
                return;
        }

        if (key.CtrlPressed || key.AltPressed)
            return;

        if (key.Unicode >= 32 && key.Unicode <= 0x10FFFF
            && !(key.Unicode >= 0xD800 && key.Unicode <= 0xDFFF))
        {
            _editor.Insert(char.ConvertFromUtf32((int)key.Unicode));
            QueueRedraw();
        }
    }

    public override void _Draw()
    {
        if (!Visible) return;

        Vector2 viewport = GetViewportRect().Size;
        if (viewport.X <= 0f || viewport.Y <= 0f)
            return;

        float chatSize = VortexArena.Game.Menu.MenuState.Cvars.GetFloat("con_chatsize");
        if (!(chatSize > 0f)) chatSize = ChatPanel.DefaultChatSize;
        int fs = Mathf.Clamp(Mathf.RoundToInt(chatSize * DpText.PixelsPerUnit), 8, 64);

        Rect2 box = AnchorProvider?.Invoke(viewport) ?? ChatPanel.ComputeFallbackPromptRect(viewport);
        box.Size = new Vector2(box.Size.X, Mathf.Max(box.Size.Y, fs + 10f));
        if (box.End.Y > viewport.Y - 4f)
            box.Position = new Vector2(box.Position.X, Mathf.Max(4f, viewport.Y - box.Size.Y - 4f));

        Color accent = _commandMode
            ? new Color(1f, 0.78f, 0.28f, 0.95f)
            : _team
                ? new Color(0.28f, 0.92f, 0.48f, 0.95f)
                : new Color(0.26f, 0.74f, 1f, 0.95f);

        Color promptColor = _commandMode
            ? new Color(1f, 0.90f, 0.55f)
            : _team
                ? new Color(0.55f, 1f, 0.62f)
                : new Color(0.76f, 0.92f, 1f);

        // Sleek dark backdrop + left mode stripe right under the chat history box.
        DrawRect(box, new Color(0.03f, 0.06f, 0.11f, 0.78f));
        DrawRect(new Rect2(box.Position, new Vector2(3f, box.Size.Y)), accent);
        DrawRect(box.Grow(-0.5f), new Color(accent.R, accent.G, accent.B, 0.42f), false, 1f);

        string prompt = _commandMode ? "] " : _team ? "say_team: " : "say: ";
        float padX = 9f;
        float textY = Mathf.Round(box.Position.Y + (box.Size.Y - fs) * 0.5f);
        float promptW = DpText.Measure(DpText.Chat, prompt, fs);

        DpText.Draw(this, DpText.Chat, new Vector2(box.Position.X + padX, textY), prompt, fs, promptColor);

        float fieldX = box.Position.X + padX + promptW;
        float fieldW = Mathf.Max(24f, box.End.X - fieldX - 10f);

        string full = _editor.Text;
        int caret = Math.Clamp(_editor.Caret, 0, full.Length);

        if (_commandMode)
        {
            DrawPlainInput(full, caret, fieldX, textY, fieldW, fs, box.End.X, accent);
            return;
        }

        // Live Xonotic color-code preview: active tags tint the text in place while any tag the caret
        // is inside or touching reveals its raw syntax (e.g. "^1", "^x0f8") so it stays effortless to edit.
        List<ChatInputSegment> segments = ChatFormatting.BuildPromptPreview(full, caret, out int displayCaret);
        var displaySb = new System.Text.StringBuilder(full.Length);
        for (int i = 0; i < segments.Count; i++)
            displaySb.Append(segments[i].Text);
        string displayPlain = displaySb.ToString();
        displayCaret = Math.Clamp(displayCaret, 0, displayPlain.Length);

        // Compute horizontal windowing so the caret always stays visible even on long lines.
        int viewStart = 0;
        float caretOffsetPx = DpText.Measure(DpText.Chat, displayPlain.Substring(0, displayCaret), fs);
        if (caretOffsetPx > fieldW - 6f)
        {
            while (viewStart < displayCaret && DpText.Measure(DpText.Chat, displayPlain.Substring(viewStart, displayCaret - viewStart), fs) > fieldW - 10f)
                viewStart++;
        }

        int viewEnd = displayPlain.Length;
        while (viewEnd > viewStart && DpText.Measure(DpText.Chat, displayPlain.Substring(viewStart, viewEnd - viewStart), fs) > fieldW)
            viewEnd--;

        List<ChatMention>? mentions = displayPlain.Contains('@') ? ChatMentions.Find(displayPlain, _localName, _names) : null;
        int segStart = 0;
        for (int i = 0; i < segments.Count; i++)
        {
            ChatInputSegment seg = segments[i];
            int segEnd = segStart + seg.Text.Length;
            int visFrom = Math.Max(segStart, viewStart);
            int visTo = Math.Min(segEnd, viewEnd);
            if (visTo > visFrom)
            {
                Color col;
                if (seg.IsRevealedTag)
                {
                    string piece = seg.Text.Substring(visFrom - segStart, visTo - visFrom);
                    float segX = fieldX + DpText.Measure(DpText.Chat, displayPlain.Substring(viewStart, visFrom - viewStart), fs);
                    Color resolved = HudText.ResolveColorTag(seg.Text, new Color(0.76f, 0.88f, 1f));
                    col = new Color(
                        Mathf.Lerp(0.64f, resolved.R, 0.45f),
                        Mathf.Lerp(0.76f, resolved.G, 0.45f),
                        Mathf.Lerp(0.90f, resolved.B, 0.45f),
                        0.92f);
                    float pieceW = DpText.Measure(DpText.Chat, piece, fs);
                    DrawRect(new Rect2(Mathf.Round(segX) - 1f, textY - 1f, pieceW + 2f, fs + 2f),
                        new Color(col.R, col.G, col.B, 0.16f));
                    DpText.Draw(this, DpText.Chat, new Vector2(segX, textY), piece, fs, col);
                }
                else
                {
                    // In stretches: a player's @name has its own color in the middle of the text's.
                    col = HudText.ResolveColorTag(seg.ColorTag, Colors.White);
                    for (int from = visFrom; from < visTo;)
                    {
                        int to = visTo;
                        Color stretch = col;
                        for (int m = 0; m < (mentions?.Count ?? 0); m++)
                        {
                            ChatMention mention = mentions![m];
                            if (!mention.Known || mention.End <= from) continue;
                            if (mention.Start > from) { to = Math.Min(to, mention.Start); break; }
                            to = Math.Min(to, mention.End);
                            stretch = HudText.ResolveColorTag(mention.Local ? ChatMentions.LocalColor : ChatMentions.OtherColor, Colors.White);
                            break;
                        }
                        float x = fieldX + DpText.Measure(DpText.Chat, displayPlain.Substring(viewStart, from - viewStart), fs);
                        DpText.Draw(this, DpText.Chat, new Vector2(x, textY), displayPlain.Substring(from, to - from), fs, stretch);
                        from = to;
                    }
                }
            }
            segStart = segEnd;
        }

        DrawCaret(displayPlain, viewStart, displayCaret, fieldX, textY, fs, box.End.X, accent);
        if (_picker.IsOpen) DrawPicker(box, viewport, fs, accent);
    }

    /// <summary>The players an <c>@</c> can mean, on top of the chat lines right over the input line: each name in its
    /// colors, and what will be typed for it.</summary>
    private void DrawPicker(Rect2 box, Vector2 viewport, int fs, Color accent)
    {
        const float pad = 9f, gap = 18f;
        float rowH = fs + 8f;
        int first = _picker.First, rows = Math.Min(ChatMentionPicker.Rows, _picker.Candidates.Count - first);
        bool more = _picker.Candidates.Count > rows;

        float nameW = 0f, handleW = 0f;
        for (int i = first; i < first + rows; i++)
        {
            nameW = Mathf.Max(nameW, DpText.Measure(DpText.Chat, HudText.Strip(_picker.Candidates[i].RawName), fs));
            handleW = Mathf.Max(handleW, DpText.Measure(DpText.Chat, "@" + _picker.Candidates[i].CleanName, fs));
        }
        float width = Mathf.Min(Mathf.Max(nameW + gap + handleW + pad * 2f + (more ? 8f : 0f), 200f), viewport.X - box.Position.X - 8f);
        float height = rows * rowH + 6f;
        float y = box.Position.Y - height - 4f;
        if (y < 4f) y = Mathf.Min(box.End.Y + 4f, viewport.Y - height - 4f);
        var panel = new Rect2(box.Position.X, Mathf.Round(y), Mathf.Round(width), Mathf.Round(height));

        DrawRect(panel, new Color(0.03f, 0.06f, 0.11f, 0.97f));
        for (int r = 0; r < rows; r++)
        {
            ChatMentionCandidate who = _picker.Candidates[first + r];
            bool selected = first + r == _picker.Selected;
            var row = new Rect2(panel.Position.X + 3f, panel.Position.Y + 3f + r * rowH, panel.Size.X - 6f, rowH);
            if (selected)
            {
                DrawRect(row, new Color(accent, 0.24f));
                DrawRect(new Rect2(row.Position, new Vector2(3f, rowH)), accent);
            }
            float textY = Mathf.Round(row.Position.Y + (rowH - fs) * 0.5f), x = panel.Position.X + pad;
            foreach (HudText.Run run in HudText.Parse(who.RawName, Colors.White))
            {
                DpText.Draw(this, DpText.Chat, new Vector2(x, textY), run.Text, fs, run.Color);
                x += DpText.Measure(DpText.Chat, run.Text, fs);
            }
            DpText.Draw(this, DpText.Chat, new Vector2(panel.Position.X + pad + nameW + gap, textY), "@" + who.CleanName, fs,
                selected ? new Color(0.92f, 0.97f, 1f) : new Color(0.62f, 0.72f, 0.84f));
        }
        if (more)
        {
            // Which part of the list this is.
            float track = panel.Size.Y - 6f, all = _picker.Candidates.Count;
            DrawRect(new Rect2(panel.End.X - 6f, panel.Position.Y + 3f + track * first / all, 2f, track * rows / all), new Color(accent, 0.8f));
        }
        DrawRect(panel.Grow(-0.5f), new Color(accent, 0.42f), false, 1f);
    }

    private void DrawPlainInput(string full, int caret, float fieldX, float textY, float fieldW, int fs, float boxRight, Color accent)
    {
        int viewStart = 0;
        float caretOffsetPx = DpText.Measure(DpText.Chat, full.Substring(0, caret), fs);
        if (caretOffsetPx > fieldW - 6f)
        {
            while (viewStart < caret && DpText.Measure(DpText.Chat, full.Substring(viewStart, caret - viewStart), fs) > fieldW - 10f)
                viewStart++;
        }

        int viewEnd = full.Length;
        while (viewEnd > viewStart && DpText.Measure(DpText.Chat, full.Substring(viewStart, viewEnd - viewStart), fs) > fieldW)
            viewEnd--;

        string visibleSlice = full.Substring(viewStart, viewEnd - viewStart);
        if (visibleSlice.Length > 0)
            DpText.Draw(this, DpText.Chat, new Vector2(fieldX, textY), visibleSlice, fs, Colors.White);

        DrawCaret(full, viewStart, caret, fieldX, textY, fs, boxRight, accent);
    }

    private void DrawCaret(string displayPlain, int viewStart, int displayCaret, float fieldX, float textY, int fs, float boxRight, Color accent)
    {
        // Crisp blinking bar caret at exact pixel offset (solid immediately after any key press).
        bool showCaret = (int)(_caretPhase * 2.2f) % 2 == 0;
        if (!showCaret)
            return;

        float cx = fieldX + DpText.Measure(DpText.Chat, displayPlain.Substring(viewStart, Math.Max(0, displayCaret - viewStart)), fs);
        cx = Mathf.Clamp(cx, fieldX, boxRight - 6f);
        DrawRect(new Rect2(Mathf.Round(cx), textY - 1f, 2f, fs + 2f), accent);
    }
}
