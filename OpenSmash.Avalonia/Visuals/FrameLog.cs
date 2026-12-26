// What happens to a frame on its way to the screen, in order and on whichever thread: for tests/desktop --handover, which
// looks for the frame that came late and at what was done before it. Nothing is noted unless that listens.
namespace OpenSmash.Visuals;

static class FrameLog
{
    internal static volatile Action<string>? Note;
}
