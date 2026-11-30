namespace Glamourer.MountReplacement;

internal struct MountScale
{
    private const float Tolerance = 0.0001f;
    private float _baseScale;
    private ushort _baseFactor;
    private float _writtenScale;

    public void Apply(ref float scale, ushort sourceFactor, ushort targetFactor)
    {
        if (!float.IsFinite(scale) || scale <= 0 || sourceFactor == 0 || targetFactor == 0)
            return;

        if (_baseFactor == 0 || !NearlyEqual(scale, _writtenScale))
        {
            _baseScale = scale;
            _baseFactor = sourceFactor;
        }

        var adjusted = _baseScale * ((float)targetFactor / _baseFactor);
        if (!float.IsFinite(adjusted) || adjusted <= 0)
            return;

        if (!NearlyEqual(scale, adjusted))
            scale = adjusted;

        _writtenScale = scale;
    }

    public void Restore(ref float scale)
    {
        if (_baseFactor != 0 && NearlyEqual(scale, _writtenScale) && !NearlyEqual(scale, _baseScale))
            scale = _baseScale;

        this = default;
    }

    private static bool NearlyEqual(float left, float right)
        => MathF.Abs(left - right) <= Tolerance;
}
