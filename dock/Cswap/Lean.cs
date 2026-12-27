#if SHIFTBAR_MAC
namespace Shiftbar;
#else
namespace Cswap;
#endif

/// `Select` as LINQ has it, but plainly written. All code of this namespace finds it before LINQ's, which in a native program is made
/// anew for every pair of types that are no classes: half of the Mac app was that, and a fifth of the engine.
internal static class Lean
{
    public static IEnumerable<R> Select<T, R>(this IEnumerable<T> all, Func<T, R> gives)
    {
        foreach (var x in all) yield return gives(x);
    }

    public static IEnumerable<R> Select<T, R>(this IEnumerable<T> all, Func<T, int, R> gives)
    {
        var i = 0;
        foreach (var x in all) yield return gives(x, i++);
    }
}
