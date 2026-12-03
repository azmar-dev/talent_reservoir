using FluentValidation;

namespace TalentReservoir.Api.Endpoints;

/// <summary>Runs the FluentValidation validator for <typeparamref name="T"/> (doc 06 §9: every request DTO).</summary>
public sealed class ValidationFilter<T>(IValidator<T> validator) : IEndpointFilter where T : class
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var arg = context.Arguments.OfType<T>().FirstOrDefault();
        if (arg is null)
            return TypedResults.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Request body is required.");
        var result = await validator.ValidateAsync(arg, context.HttpContext.RequestAborted);
        if (!result.IsValid)
            return TypedResults.ValidationProblem(result.ToDictionary());
        return await next(context);
    }
}

public static class ValidationExtensions
{
    public static RouteHandlerBuilder Validate<T>(this RouteHandlerBuilder builder) where T : class =>
        builder.AddEndpointFilter<ValidationFilter<T>>().ProducesValidationProblem();

    public static IRuleBuilderOptions<T, string> ValidEmail<T>(this IRuleBuilder<T, string> rule) =>
        rule.NotEmpty().MaximumLength(254).Must(Infrastructure.Messaging.EmailAddressRules.IsValid).WithMessage("Enter a valid email address.");

    /// <summary>Bounds only. Policy rules (length, common list) live in Identity's validators.</summary>
    public static IRuleBuilderOptions<T, string> PasswordInput<T>(this IRuleBuilder<T, string> rule) =>
        rule.NotEmpty().MaximumLength(256);

    public static IRuleBuilderOptions<T, string?> CodeInput<T>(this IRuleBuilder<T, string?> rule) =>
        rule.MaximumLength(32);

    public static IRuleBuilderOptions<T, string> TokenInput<T>(this IRuleBuilder<T, string> rule) =>
        rule.NotEmpty().MaximumLength(1024);
}
