using Xunit;

namespace Kaeo.LlmProxy.Tests;

/// <summary>
/// Groups tests that assign process-wide environment variables, so they never run concurrently.
/// </summary>
/// <remarks>
/// Environment variables are process state, not test state: xUnit's default parallelism across
/// classes would let one test read a variable another has temporarily set. Any test that calls
/// <see cref="Environment.SetEnvironmentVariable(string, string)"/> belongs here and must restore
/// the previous value in a <c>finally</c>.
/// </remarks>
[CollectionDefinition("ProcessEnvironment", DisableParallelization = true)]
public class ProcessEnvironmentCollection
{
}
