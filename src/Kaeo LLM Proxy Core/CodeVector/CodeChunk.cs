

namespace Kaeo.LlmProxy.Module.CodeVector;

public sealed record CodeChunk(int Index, int StartLine, int EndLine, string Text);
