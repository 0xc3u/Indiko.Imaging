namespace Indiko.Imaging.Benchmarks;

/// <summary>
/// Runs catalog scenarios against one imaging library. A harness supplies one of these; the
/// benchmark class, the corpus and the result format are shared.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Supports"/> is the honest list of what the library can do today. A scenario it does
/// not support is reported as pending, never faked with a stand-in.
/// </para>
/// <para>
/// Everything outside the measured operation happens in <see cref="Setup"/>: reading the file,
/// decoding the source of an encode or process scenario. <see cref="Run"/> must do the whole
/// operation every call and return its result, so nothing can be optimised away or cached
/// between invocations.
/// </para>
/// </remarks>
public abstract class ScenarioRunner : IDisposable
{
    /// <summary>Whether the library can run this scenario.</summary>
    public abstract bool Supports(Scenario scenario);

    /// <summary>Prepare inputs. Not measured.</summary>
    public abstract void Setup(Scenario scenario, Corpus corpus);

    /// <summary>The measured operation.</summary>
    public abstract object? Run();

    /// <summary>
    /// Undo whatever <see cref="Run"/> produced, if the runner keeps it. Called after each
    /// measured invocation's result has been consumed.
    /// </summary>
    public virtual void Release(object? result)
    {
        if (result is IDisposable disposable)
        {
            disposable.Dispose();
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    /// <summary>Release inputs held since <see cref="Setup"/>.</summary>
    protected virtual void Dispose(bool disposing)
    {
    }
}
