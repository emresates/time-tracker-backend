using FluentValidation;
using LifeTracker.Api.DTOs;

namespace LifeTracker.Api.Validators;

public sealed class ActivityValidator : AbstractValidator<ActivityInput>
{
    public ActivityValidator()
    {
        RuleFor(x => x.Description).MaximumLength(4000);
        RuleFor(x => x.Tags).Must(tags => tags is null || tags.Length <= 30)
            .WithMessage("Provide up to 30 tags.");
        RuleForEach(x => x.Tags).Must(tag => !string.IsNullOrWhiteSpace(tag) && tag.Trim().Length <= 60)
            .WithMessage("Tags must contain 1 to 60 characters.");
    }
}
