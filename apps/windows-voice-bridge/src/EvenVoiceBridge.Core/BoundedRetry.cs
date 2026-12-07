using System.Runtime.InteropServices;

namespace EvenVoiceBridge.Core;

public static class BoundedClipboardRetry
{
    public static bool TryExecute(Action operation, int maximumAttempts, Action waitBetweenAttempts)
    {
        if (maximumAttempts < 1) throw new ArgumentOutOfRangeException(nameof(maximumAttempts));
        for (var attempt = 1; attempt <= maximumAttempts; attempt++)
        {
            try
            {
                operation();
                return true;
            }
            catch (ExternalException) when (attempt < maximumAttempts)
            {
                waitBetweenAttempts();
            }
            catch (ExternalException)
            {
                return false;
            }
        }
        return false;
    }
}
