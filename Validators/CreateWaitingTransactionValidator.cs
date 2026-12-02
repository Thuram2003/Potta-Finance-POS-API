using FluentValidation;
using PottaAPI.Models;

namespace PottaAPI.Validators
{
    // Validates waiting transaction creation
    public class CreateWaitingTransactionValidator : AbstractValidator<CreateWaitingTransactionDto>
    {
        public CreateWaitingTransactionValidator()
        {
            RuleFor(x => x.StaffId)
                .GreaterThanOrEqualTo(0)
                .WithMessage("StaffId cannot be negative");

            RuleFor(x => x.Items)
                .NotEmpty()
                .WithMessage("Order must contain at least one item")
                .Must(items => items != null && items.Any())
                .WithMessage("Items list cannot be null or empty");

            RuleForEach(x => x.Items).ChildRules(item =>
            {
                item.RuleFor(x => x.ProductId)
                    .Must((itemDto, prodId) => !string.IsNullOrWhiteSpace(prodId) || !string.IsNullOrWhiteSpace(itemDto.Id))
                    .WithMessage("ProductId is required for each item");

                item.RuleFor(x => x.Name)
                    .Must((itemDto, name) => !string.IsNullOrWhiteSpace(name) || !string.IsNullOrWhiteSpace(itemDto.Title) || !string.IsNullOrWhiteSpace(itemDto.ProductName))
                    .WithMessage("Product name is required for each item")
                    .MaximumLength(200)
                    .WithMessage("Product name cannot exceed 200 characters");

                item.RuleFor(x => x.Quantity)
                    .GreaterThan(0)
                    .WithMessage("Quantity must be greater than 0");

                item.RuleFor(x => x.Price)
                    .GreaterThanOrEqualTo(0)
                    .WithMessage("Price cannot be negative");

                item.RuleFor(x => x.SubTotal)
                    .GreaterThanOrEqualTo(0)
                    .WithMessage("SubTotal cannot be negative");
            });

            RuleFor(x => x.TableId)
                .MaximumLength(50)
                .When(x => !string.IsNullOrWhiteSpace(x.TableId))
                .WithMessage("TableId cannot exceed 50 characters");

            RuleFor(x => x.CustomerId)
                .MaximumLength(50)
                .When(x => !string.IsNullOrWhiteSpace(x.CustomerId))
                .WithMessage("CustomerId cannot exceed 50 characters");
        }
    }
}
