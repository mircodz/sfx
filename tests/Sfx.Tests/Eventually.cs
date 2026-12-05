namespace Sfx.Tests;

/// <summary>Waits for what another thread does.</summary>
internal static class Eventually
{
    /// <summary>Fails if <paramref name="condition"/> doesn't hold within ten seconds.</summary>
    public static async Task Until(Func<bool> condition)
    {
        for (var i = 0; i < 1000 && !condition(); i++)
        {
            await Task.Delay(10);
        }
        Assert.True(condition());
    }
}
