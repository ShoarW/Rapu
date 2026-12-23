namespace Rapu;

/// <summary>A segment file of an index (<see cref="SearchIndex.SegmentStats"/>): its name, documents (deleted ones included) and chunks.</summary>
public readonly record struct IndexSegment(string Name, int Docs, int Chunks);

/// <summary>A facet field (<see cref="SearchIndex.FieldStats"/>): documents with it, documents with numbers in it, and distinct keyword values.</summary>
public readonly record struct IndexField(string Name, int Docs, int NumberDocs, int Values);
