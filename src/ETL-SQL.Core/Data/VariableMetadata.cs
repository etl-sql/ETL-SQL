namespace ETL_SQL.Data;

public class VariableMetadata
{
    public bool IsSensitive { get; set; }
    public bool IsSecret { get; set; }
    /// <summary>
    /// A protected variable: <c>ENCRYPTED</c>, its aliases <c>SECRET</c> and <c>SENSITIVE</c>, or the
    /// <c>PASSWORD</c> modifier. Older metadata and checkpoints may set either flag, so both count.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsProtected => IsSensitive || IsSecret;
    public bool IsInput { get; set; }
    public bool IsOutput { get; set; }
    public bool IsRequired { get; set; }
    /// <summary>True if the variable has been explicitly declared in the current script (not just injected as a parameter).</summary>
    public bool IsDeclared { get; set; }
    /// <summary>
    /// True when an injected runtime input (<see cref="IsInput"/> with <see cref="IsDeclared"/> false)
    /// has been matched to an explicit non-protected <c>DECLARE</c> in the current script.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsClassifiedNonSensitive { get; set; }
    /// <summary>
    /// True when variable-display projections must mask the value: either the variable is protected
    /// or it is an unclassified runtime input whose sensitivity has not yet been declared.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool ShouldMaskDisplay => IsProtected || (IsInput && !IsDeclared && !IsClassifiedNonSensitive);
    public string? DataType { get; set; }
}
