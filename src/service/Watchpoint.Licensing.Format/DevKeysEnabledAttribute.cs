namespace Watchpoint.Licensing.Format;

/// <summary>
/// Marker applied to this assembly only when compiled with the <c>WATCHPOINT_DEV_KEYS</c> constant (spec LIC §4):
/// in that build, and only then, <see cref="EmbeddedKeys"/> additionally trusts <see cref="EmbeddedKeys.DevKeyId"/>.
/// Release builds must never define the constant (CI checks that the attribute is absent from the shipped assembly).
/// </summary>
[AttributeUsage(AttributeTargets.Assembly)]
public sealed class DevKeysEnabledAttribute : Attribute;
