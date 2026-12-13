namespace Psps.Core.Abstractions.Index;

/// <summary>The rule a <c>config_json</c> field name must pass before
/// <see cref="IPartitionRepository.UpdateConfigFieldAsync"/> writes it. The name is interpolated into a
/// SQLite JSON path (<c>$.name</c>), where it cannot be a parameter, so it is held to a plain identifier:
/// one or more ASCII letters, digits or <c>_</c>. One home for the rule, so the repository and the test
/// fake enforce the same thing.</summary>
public static class ConfigFieldName
{
    public static bool IsPlainIdentifier(string? field) =>
        !string.IsNullOrEmpty(field) && field.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');
}
