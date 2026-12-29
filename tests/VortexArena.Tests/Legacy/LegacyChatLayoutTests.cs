using VortexArena.Engine.Simulation;
using VortexArena.Legacy.Presentation;
using Xunit;

namespace VortexArena.Tests.Legacy;

public sealed class LegacyChatLayoutTests
{
    private static CvarService LegacyChatCvars(
        int conChat = 5,
        float conChatSize = 8f,
        float conChatWidth = 0.4f,
        int conChatRect = 1,
        float conChatRectX = 0f,
        float conChatRectY = 0.77f,
        int conChatPos = -9)
    {
        var cvars = new CvarService();
        cvars.Register("con_chat", conChat.ToString());
        cvars.Register("con_chatsize", conChatSize.ToString(System.Globalization.CultureInfo.InvariantCulture));
        cvars.Register("con_chatwidth", conChatWidth.ToString(System.Globalization.CultureInfo.InvariantCulture));
        cvars.Register("con_chatrect", conChatRect.ToString());
        cvars.Register("con_chatrect_x", conChatRectX.ToString(System.Globalization.CultureInfo.InvariantCulture));
        cvars.Register("con_chatrect_y", conChatRectY.ToString(System.Globalization.CultureInfo.InvariantCulture));
        cvars.Register("con_chatpos", conChatPos.ToString());
        return cvars;
    }

    [Theory]
    [InlineData(640, 360, 1280, 720, 14)]
    [InlineData(640, 360, 1920, 1080, 16)]
    [InlineData(800, 450, 2560, 1440, 22)]
    public void ChatRect_PromptOpen_ShiftsChatLinesStrictlyAbovePromptBox(
        float conW, float conH, float vpW, float vpH, float promptFontPx)
    {
        var cvars = LegacyChatCvars();

        LegacyChatLayoutResult closed = LegacyChatLayout.Compute(cvars, conW, conH, vpW, vpH, promptFontPx, promptOpen: false);
        LegacyChatLayoutResult open = LegacyChatLayout.Compute(cvars, conW, conH, vpW, vpH, promptFontPx, promptOpen: true);

        Assert.True(closed.Valid);
        Assert.True(open.Valid);
        Assert.Equal(5, closed.MaxLines);

        float scaleY = vpH / conH;
        float openLinesBottomPx = open.LinesBottomCon * scaleY;

        // Every drawn chat line sits strictly above the prompt box with at least PromptGapPx clearance.
        Assert.True(openLinesBottomPx <= open.PromptYPx - LegacyChatLayout.PromptGapPx + 0.05f,
            $"Chat lines bottom ({openLinesBottomPx:0.0}px) overlaps prompt top ({open.PromptYPx:0.0}px)");
        Assert.True(open.LinesBottomCon < closed.LinesBottomCon);
        Assert.True(open.PromptYPx >= 4f && open.PromptYPx + open.PromptHeightPx <= vpH - 4f + 0.05f);
    }

    [Theory]
    [InlineData(-9)]
    [InlineData(-2)]
    [InlineData(4)]
    public void NonRectChatPos_PromptOpen_NeverOverlapsChatLines(int chatPos)
    {
        var cvars = LegacyChatCvars(conChatRect: 0, conChatPos: chatPos, conChat: 6, conChatSize: 10f);
        const float conW = 640f, conH = 360f, vpW = 1280f, vpH = 720f, fontPx = 16f;

        LegacyChatLayoutResult open = LegacyChatLayout.Compute(cvars, conW, conH, vpW, vpH, fontPx, promptOpen: true);
        Assert.True(open.Valid);
        Assert.True(open.MaxLines >= 1);

        float scaleY = vpH / conH;
        float openLinesBottomPx = open.LinesBottomCon * scaleY;
        Assert.True(openLinesBottomPx <= open.PromptYPx - LegacyChatLayout.PromptGapPx + 0.05f);
    }

    [Fact]
    public void NearBottomEdge_PromptClampsInsideViewportAndLinesStayAboveIt()
    {
        // Chat rect placed at the very bottom of the screen with a large chat font.
        var cvars = LegacyChatCvars(conChat: 4, conChatSize: 10f, conChatRect: 1, conChatRectX: 0.02f, conChatRectY: 0.96f);
        const float conW = 640f, conH = 360f, vpW = 1280f, vpH = 720f, fontPx = 28f;

        LegacyChatLayoutResult open = LegacyChatLayout.Compute(cvars, conW, conH, vpW, vpH, fontPx, promptOpen: true);
        Assert.True(open.Valid);
        Assert.True(open.PromptYPx + open.PromptHeightPx <= vpH - 4f + 0.05f);
        Assert.True(open.LinesBottomCon * (vpH / conH) <= open.PromptYPx - LegacyChatLayout.PromptGapPx + 0.05f);
    }

    [Fact]
    public void ZeroChatLinesOrFallbackSizeAndInvalidInputs_HandledCleanly()
    {
        // con_chat 0 draws 0 history lines while still providing a valid bottom-left prompt anchor.
        var zeroLines = LegacyChatCvars(conChat: 0);
        LegacyChatLayoutResult r0 = LegacyChatLayout.Compute(zeroLines, 640f, 360f, 1280f, 720f, 14f, promptOpen: true);
        Assert.True(r0.Valid);
        Assert.Equal(0, r0.MaxLines);
        Assert.True(r0.PromptYPx >= LegacyChatLayout.ViewportMarginPx);

        // con_chatsize 0 falls back to DarkPlaces' 8-unit line size.
        var zeroSize = LegacyChatCvars(conChatSize: 0f);
        LegacyChatLayoutResult rSize = LegacyChatLayout.Compute(zeroSize, 640f, 360f, 1280f, 720f, 14f, promptOpen: true);
        Assert.True(rSize.Valid);
        Assert.Equal(8f, rSize.LineSizeCon);

        // Null cvars or non-positive viewport/console dimensions return invalid.
        Assert.False(LegacyChatLayout.Compute(null, 640f, 360f, 1280f, 720f, 14f, promptOpen: true).Valid);
        Assert.False(LegacyChatLayout.Compute(zeroLines, 0f, 360f, 1280f, 720f, 14f, promptOpen: true).Valid);
    }
}
