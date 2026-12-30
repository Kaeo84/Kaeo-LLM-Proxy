namespace Kaeo.LlmProxy.Core.Models;

/// <summary>
/// What kind of upstream model a mapping points at. The proxy routes and renders differently per
/// kind: chat completions for <see cref="Llm"/>, embeddings endpoints for <see cref="Embedding"/>,
/// the decision-flow pipeline for <see cref="Decision"/>, and generation endpoints for the image
/// and video kinds. Defaults to <see cref="Llm"/> so existing rows keep their meaning.
/// </summary>
internal enum ModelType
{
    Llm,
    Embedding,
    Decision,
    Image,
    Video,
    Vision,
}