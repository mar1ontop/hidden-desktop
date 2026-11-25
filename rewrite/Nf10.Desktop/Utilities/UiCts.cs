namespace Nf10.Desktop;


internal static class UiCts
{
    public static void CancelAndClear(ref CancellationTokenSource? field)
    {
        var previous = field;
        field = null;
        if (previous is null)
        {
            return;
        }

        CancelQuietly(previous);
    }

    public static void CancelAndReplace(ref CancellationTokenSource? field, CancellationTokenSource replacement)
    {
        var previous = field;
        field = replacement;
        if (previous is null)
        {
            return;
        }

        CancelQuietly(previous);
    }

    private static void CancelQuietly(CancellationTokenSource previous)
    {
        try { previous.Cancel(); } catch { }


    }
}
