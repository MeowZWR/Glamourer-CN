using Dalamud.Hooking;
using Luna;

namespace Glamourer.Interop;

internal static class OptionalHooks
{
    public static Task<Hook<T>> Signature<T>(HookManager hooks, string name, string signature, T detour) where T : Delegate
        => Watch(hooks.CreateHook(name, signature, detour, true), name);

    public static Task<Hook<T>> Address<T>(HookManager hooks, string name, Func<nint> address, T detour) where T : Delegate
    {
        try
        {
            var pointer = address();
            if (pointer > 0)
                return Watch(hooks.CreateHook(name, pointer, detour, true), name);
        }
        catch (Exception ex)
        {
            return Missing<T>(name, ex);
        }

        return Missing<T>(name);
    }

    private static Task<Hook<T>> Watch<T>(Task<Hook<T>?> task, string name) where T : Delegate
        => task.ContinueWith(t =>
        {
            if (t.IsCompletedSuccessfully && t.Result is not null)
                return t.Result;

            if (!t.IsCanceled)
                Report(name, t.Exception);
            return null!;
        }, TaskScheduler.Default);

    private static Task<Hook<T>> Missing<T>(string name, Exception? ex = null) where T : Delegate
    {
        Report(name, ex);
        return Task.FromResult<Hook<T>>(null!);
    }

    private static void Report(string name, Exception? ex)
    {
        if (ex is null)
            Glamourer.Log.Warning($"Hook {name} was not installed.");
        else
            Glamourer.Log.Warning($"Hook {name} was not installed.\n{ex}");
    }
}
