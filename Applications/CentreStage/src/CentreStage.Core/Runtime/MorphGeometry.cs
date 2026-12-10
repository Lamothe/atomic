using System.Numerics;

namespace Atomic.CentreStage.Core;

/// <summary>Reusable mesh-space vertex data for one instance of a morphable primitive.</summary>
public sealed class MorphGeometry
{
    private readonly RuntimePrimitive _source;
    private readonly float[] _weights;

    public Vector3[] Positions { get; }
    public Vector3[]? Normals { get; }
    public Vector4[]? Tangents { get; }

    public MorphGeometry(RuntimePrimitive source)
    {
        _source = source;
        _weights = new float[source.MorphTargets.Count];
        Positions = source.Positions.ToArray();
        Normals = source.Normals?.ToArray();
        Tangents = source.Tangents?.ToArray();
    }

    /// <summary>Applies object-space deltas before skinning. Returns true if the weights changed.</summary>
    public bool Apply(ReadOnlySpan<float> weights)
    {
        if (weights.Length != _weights.Length)
        {
            throw new ArgumentException("Expected one weight per morph target.", nameof(weights));
        }

        if (weights.SequenceEqual(_weights))
        {
            return false;
        }

        weights.CopyTo(_weights);
        _source.Positions.CopyTo(Positions, 0);
        _source.Normals?.CopyTo(Normals!, 0);
        _source.Tangents?.CopyTo(Tangents!, 0);
        for (var target = 0; target < _weights.Length; target++)
        {
            var weight = _weights[target];
            if (weight == 0f)
            {
                continue;
            }

            var deltas = _source.MorphTargets[target];
            AddDeltas(Positions, deltas.Positions, weight);
            AddDeltas(Normals, deltas.Normals, weight);
            if (Tangents is { } tangents && deltas.Tangents is { } tangentDeltas)
            {
                for (var i = 0; i < tangents.Length; i++)
                {
                    tangents[i] += new Vector4(tangentDeltas[i] * weight, 0f);
                }
            }
        }

        return true;
    }

    private static void AddDeltas(Vector3[]? values, Vector3[]? deltas, float weight)
    {
        if (values is null || deltas is null)
        {
            return;
        }

        for (var i = 0; i < values.Length; i++)
        {
            values[i] += deltas[i] * weight;
        }
    }
}
