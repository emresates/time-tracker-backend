using System.Collections;
using System.Collections.Concurrent;
using System.ComponentModel.DataAnnotations;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using LifeTracker.Api.Common;

namespace LifeTracker.Api.Validators;

/// <summary>
/// Data-annotation validation for inputs that do not pass through MVC model binding (sync payloads).
/// Positional records declare their rules on primary-constructor parameters, which MVC honours but
/// <see cref="Validator.TryValidateObject(object, ValidationContext, ICollection{ValidationResult}?, bool)"/> ignores,
/// so this reads both property and constructor-parameter attributes and walks nested DTOs and DTO arrays.
/// </summary>
public static class RecordValidator
{
    private const int MaxDepth = 8;
    private static readonly ConcurrentDictionary<Type, Member[]> Members = new();

    private sealed record Member(PropertyInfo Property, RequiredAttribute? Required, ValidationAttribute[] Rules, bool Nested);

    public static void ThrowIfInvalid([NotNull] object? input)
    {
        if (input is null)
            throw ApiException.Invalid("A payload is required.");
        var errors = new List<string>();
        Validate(input, "", errors, 0);
        if (errors.Count > 0)
            throw ApiException.Invalid(string.Join(" ", errors));
    }

    private static void Validate(object instance, string prefix, List<string> errors, int depth)
    {
        foreach (var member in Members.GetOrAdd(instance.GetType(), Describe))
        {
            var value = member.Property.GetValue(instance);
            var name = prefix + member.Property.Name;
            var context = new ValidationContext(instance) { MemberName = member.Property.Name, DisplayName = name };
            if (member.Required?.GetValidationResult(value, context) is { } missing)
            {
                errors.Add(missing.ErrorMessage ?? $"{name} is required.");
                continue;
            }
            if (value is null)
                continue;
            foreach (var rule in member.Rules)
                if (rule.GetValidationResult(value, context) is { } error)
                    errors.Add(error.ErrorMessage ?? $"{name} is invalid.");
            if (!member.Nested || depth >= MaxDepth)
                continue;

            if (value is IEnumerable items)
            {
                var index = 0;
                foreach (var item in items)
                {
                    if (item is null)
                        errors.Add($"{name}[{index}] is required.");
                    else
                        Validate(item, $"{name}[{index}].", errors, depth + 1);
                    index++;
                }
            }
            else
            {
                Validate(value, name + ".", errors, depth + 1);
            }
        }
    }

    private static Member[] Describe(Type type)
    {
        var properties = type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(x => x.CanRead && x.GetIndexParameters().Length == 0).ToArray();
        // The primary constructor of a positional record: every parameter maps to a property of the same name and type.
        var parameters = type.GetConstructors()
            .Where(c => c.GetParameters().All(p => properties.Any(x => x.Name == p.Name && x.PropertyType == p.ParameterType)))
            .MaxBy(c => c.GetParameters().Length)?.GetParameters() ?? [];
        return properties.Select(property =>
        {
            ValidationAttribute[] attributes =
            [
                .. property.GetCustomAttributes<ValidationAttribute>(true),
                .. parameters.Where(x => x.Name == property.Name).SelectMany(x => x.GetCustomAttributes<ValidationAttribute>(true))
            ];
            return new Member(property, attributes.OfType<RequiredAttribute>().FirstOrDefault(),
                attributes.Where(x => x is not RequiredAttribute).ToArray(), IsDto(ElementType(property.PropertyType)));
        }).ToArray();
    }

    private static Type ElementType(Type type) =>
        type == typeof(string) ? type
        : type.IsArray ? type.GetElementType()!
        : type.GetInterfaces().Append(type).FirstOrDefault(x => x.IsGenericType &&
            x.GetGenericTypeDefinition() == typeof(IEnumerable<>))?.GetGenericArguments()[0] ?? type;

    private static bool IsDto(Type type) =>
        type.IsClass && type != typeof(string) && type.Assembly == typeof(RecordValidator).Assembly;
}
