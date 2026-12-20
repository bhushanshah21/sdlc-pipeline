namespace Factory.Contracts.Validation;

public sealed record SchemaValidationResult(bool IsValid, IReadOnlyList<string> Errors)
{
    public static SchemaValidationResult Valid { get; } = new(true, []);

    public static SchemaValidationResult Invalid(params string[] errors) => new(false, errors);

    public override string ToString() => IsValid ? "valid" : string.Join(Environment.NewLine, Errors);
}
