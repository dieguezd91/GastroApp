using GastroApp.Data;
using GastroApp.Models;
using Microsoft.EntityFrameworkCore;

namespace GastroApp.Services;

/// <summary>Transactional PostgreSQL store for cash registers, POS sales, refunds, daily summaries, and P12 idempotency.</summary>
public class PostgresSalesAndCashStore
{
    private const string ScopeSale = "sale";
    private const string ScopeRefund = "sale_refund";
    private const string ScopeCashMovement = "cash_movement";
    private const string ScopeCashClose = "cash_close";

    private readonly IDbContextFactory<GastroDbContext> _dbFactory;

    public PostgresSalesAndCashStore(IDbContextFactory<GastroDbContext> dbFactory)
    {
        _dbFactory = dbFactory;
    }

    public async Task<CashRegister> OpenRegisterAsync(
        int businessId,
        int branchId,
        decimal initialAmount,
        User? actor,
        CancellationToken cancellationToken = default)
    {
        if (initialAmount < 0m)
        {
            throw new InvalidOperationException("El monto inicial no puede ser negativo.");
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        await EnsureLivePermissionAsync(db, businessId, actor, Permission.ManageCash, cancellationToken);
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);

        var anyOpen = await db.CashRegisters
            .AsNoTracking()
            .AnyAsync(r => r.BusinessId == businessId && r.BranchId == branchId && r.IsOpen, cancellationToken);
        if (anyOpen)
        {
            throw new InvalidOperationException("Ya hay una caja abierta.");
        }

        var register = new CashRegister
        {
            BusinessId = businessId,
            BranchId = branchId,
            OpenDate = DateTime.UtcNow,
            InitialAmount = initialAmount,
            IsOpen = true
        };
        db.CashRegisters.Add(register);
        await db.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return register;
    }

    public async Task<CashRegister?> GetCurrentRegisterAsync(
        int businessId,
        int branchId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var open = await db.CashRegisters
            .AsNoTracking()
            .FirstOrDefaultAsync(r => r.BusinessId == businessId && r.BranchId == branchId && r.IsOpen, cancellationToken);
        if (open != null)
        {
            return open;
        }

        return await db.CashRegisters
            .AsNoTracking()
            .Where(r => r.BusinessId == businessId && r.BranchId == branchId)
            .OrderByDescending(r => r.OpenDate)
            .ThenByDescending(r => r.Id)
            .FirstOrDefaultAsync(cancellationToken);
    }

    public async Task<CashCountReview> GetCountReviewAsync(
        int businessId,
        int branchId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var register = await db.CashRegisters
            .AsNoTracking()
            .FirstOrDefaultAsync(r => r.BusinessId == businessId && r.BranchId == branchId && r.IsOpen, cancellationToken)
            ?? throw new InvalidOperationException("No hay caja abierta");

        return await BuildReviewAsync(db, register, cancellationToken);
    }

    public async Task<CashMovement> RecordManualMovementAsync(
        int businessId,
        int branchId,
        CashMovementType type,
        decimal amount,
        string? reason,
        User? actor,
        Guid? clientOperationId = null,
        CancellationToken cancellationToken = default)
    {
        if (clientOperationId == Guid.Empty)
        {
            throw new InvalidOperationException("El identificador de operación no puede ser vacío.");
        }
        if (type != CashMovementType.Income && type != CashMovementType.Expense && type != CashMovementType.Withdrawal)
        {
            throw new InvalidOperationException("El tipo de movimiento manual no es válido.");
        }
        if (amount <= 0m)
        {
            throw new InvalidOperationException("El monto debe ser mayor que cero.");
        }
        var trimmedReason = reason?.Trim();
        if (string.IsNullOrWhiteSpace(trimmedReason))
        {
            throw new InvalidOperationException("Debe indicar un motivo para el movimiento.");
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var liveUser = await EnsureLivePermissionAsync(db, businessId, actor, Permission.ManageCash, cancellationToken);
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);

        var payloadHash = OperationFingerprint.ForCashMovement(type, amount, trimmedReason);
        if (clientOperationId is Guid opId)
        {
            var existingRecord = await db.IdempotencyRecords
                .AsNoTracking()
                .FirstOrDefaultAsync(r => r.BusinessId == businessId && r.OperationScope == ScopeCashMovement && r.ClientOperationId == opId, cancellationToken);
            if (existingRecord != null)
            {
                if (!string.Equals(existingRecord.PayloadHash, payloadHash, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("El identificador de operación ya fue utilizado para otra operación distinta.");
                }

                return await db.CashMovements
                    .AsNoTracking()
                    .FirstAsync(m => m.BusinessId == businessId && m.Id == existingRecord.ResourceId, cancellationToken);
            }
        }

        var register = await db.CashRegisters
            .FirstOrDefaultAsync(r => r.BusinessId == businessId && r.BranchId == branchId && r.IsOpen, cancellationToken)
            ?? throw new InvalidOperationException("Debe haber una caja abierta para registrar movimientos.");

        var available = await GetExpectedCashAsync(db, register, cancellationToken);
        if (type != CashMovementType.Income && amount > available)
        {
            throw new InvalidOperationException("El monto supera el efectivo disponible en caja.");
        }

        var movement = new CashMovement
        {
            BusinessId = businessId,
            BranchId = branchId,
            CashRegisterId = register.Id,
            Date = DateTime.UtcNow,
            Type = type,
            Amount = amount,
            UserId = liveUser?.Id,
            Username = liveUser?.Username,
            Reason = trimmedReason,
            ClientOperationId = clientOperationId
        };

        db.CashMovements.Add(movement);
        await db.SaveChangesAsync(cancellationToken);

        if (clientOperationId is Guid newOpId)
        {
            db.IdempotencyRecords.Add(new IdempotencyRecord
            {
                BusinessId = businessId,
                BranchId = branchId,
                OperationScope = ScopeCashMovement,
                ClientOperationId = newOpId,
                PayloadHash = payloadHash,
                ResourceId = movement.Id,
                CreatedAtUtc = DateTime.UtcNow
            });
            await db.SaveChangesAsync(cancellationToken);
        }

        await tx.CommitAsync(cancellationToken);
        return movement;
    }

    public async Task<Sale> CompleteSaleAsync(
        int businessId,
        int branchId,
        Sale sale,
        User? seller,
        CancellationToken cancellationToken = default)
    {
        if (sale == null || sale.Items == null || sale.Items.Count == 0)
        {
            throw new InvalidOperationException("La venta debe contener al menos un producto.");
        }
        if (sale.ClientOperationId == Guid.Empty)
        {
            throw new InvalidOperationException("El identificador de operación no puede ser vacío.");
        }
        if (sale.RecordedOffline && !sale.ClientRecordedAt.HasValue)
        {
            throw new InvalidOperationException("Una venta sin conexión debe indicar la fecha y hora registrada en el dispositivo.");
        }
        if (!sale.RecordedOffline && sale.ClientRecordedAt.HasValue)
        {
            throw new InvalidOperationException("Solo las ventas registradas sin conexión informan fecha del dispositivo.");
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var liveUser = await EnsureLivePermissionAsync(db, businessId, seller, Permission.SellPos, cancellationToken);
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);

        var payloadHash = OperationFingerprint.ForSaleCheckout(sale);
        if (sale.ClientOperationId is Guid opId)
        {
            var existingRecord = await db.IdempotencyRecords
                .AsNoTracking()
                .FirstOrDefaultAsync(r => r.BusinessId == businessId && r.OperationScope == ScopeSale && r.ClientOperationId == opId, cancellationToken);
            if (existingRecord != null)
            {
                if (!string.Equals(existingRecord.PayloadHash, payloadHash, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("El identificador de operación ya fue utilizado para otra operación distinta.");
                }

                var stored = await db.Sales
                    .AsNoTracking()
                    .Include(s => s.Items.OrderBy(i => i.LineIndex))
                        .ThenInclude(i => i.StockConsumption)
                    .Include(s => s.Payments)
                    .Include(s => s.StockConsumption)
                    .FirstAsync(s => s.BusinessId == businessId && s.Id == existingRecord.ResourceId, cancellationToken);
                NormalizeLoadedSaleSnapshots(stored);
                return stored;
            }
        }

        var register = await db.CashRegisters
            .FirstOrDefaultAsync(r => r.BusinessId == businessId && r.BranchId == branchId && r.IsOpen, cancellationToken)
            ?? throw new InvalidOperationException("Debe haber una caja abierta para vender.");

        foreach (var item in sale.Items)
        {
            if (item == null || item.Quantity <= 0)
            {
                throw new InvalidOperationException("La cantidad de cada producto debe ser un entero positivo.");
            }
            var lineValidation = SaleService.ValidateDiscount(item.DiscountType, item.DiscountValue, item.GrossSubtotal, $"El descuento de {item.ProductName}");
            if (!lineValidation.IsValid)
            {
                throw new InvalidOperationException(lineValidation.ErrorMessage);
            }
        }

        var saleDiscountValidation = SaleService.ValidateDiscount(sale.DiscountType, sale.DiscountValue, sale.Subtotal, "El descuento de la venta");
        if (!saleDiscountValidation.IsValid)
        {
            throw new InvalidOperationException(saleDiscountValidation.ErrorMessage);
        }

        var paymentValidation = SaleService.ValidatePayments(sale.Payments, sale.Total);
        if (!paymentValidation.IsValid)
        {
            throw new InvalidOperationException(paymentValidation.ErrorMessage);
        }

        var productIds = sale.Items.Select(i => i.ProductId).Distinct().ToList();
        var products = await db.Products
            .AsNoTracking()
            .Where(p => p.BusinessId == businessId && productIds.Contains(p.Id))
            .ToDictionaryAsync(p => p.Id, cancellationToken);

        foreach (var item in sale.Items)
        {
            if (!products.TryGetValue(item.ProductId, out var product))
            {
                throw new InvalidOperationException("Uno de los productos de la venta ya no existe.");
            }
            if (!product.IsActive)
            {
                throw new InvalidOperationException($"El producto {product.Name} está inactivo y no se puede vender.");
            }
        }

        var recipes = await db.Recipes
            .AsNoTracking()
            .Include(r => r.Ingredients)
            .Where(r => r.BusinessId == businessId)
            .ToListAsync(cancellationToken);

        var ingredients = await db.Ingredients
            .Where(i => i.BusinessId == businessId && i.BranchId == branchId)
            .ToDictionaryAsync(i => i.Id, cancellationToken);

        var perLineConsumptions = new Dictionary<int, List<SaleStockConsumption>>();
        var totalDeductions = new Dictionary<int, decimal>();

        for (var lineIndex = 0; lineIndex < sale.Items.Count; lineIndex++)
        {
            var item = sale.Items[lineIndex];
            perLineConsumptions[lineIndex] = new List<SaleStockConsumption>();
            var product = products[item.ProductId];
            var recipe = product.RecipeId is int recipeId
                ? recipes.FirstOrDefault(r => r.Id == recipeId)
                : recipes.FirstOrDefault(r => r.Name == item.ProductName);
            if (recipe == null)
            {
                continue;
            }

            var yieldDivisor = recipe.Yield > 0 ? (decimal)recipe.Yield : 1m;
            foreach (var ri in recipe.Ingredients)
            {
                if (!ingredients.TryGetValue(ri.IngredientId, out var ingredient))
                {
                    continue;
                }

                var converted = UnitConverter.Convert(ri.Quantity * item.Quantity / yieldDivisor, ri.Unit, ingredient.Unit);
                if (!converted.HasValue)
                {
                    continue;
                }
                if (converted.Value <= 0m)
                {
                    throw new InvalidOperationException("La receta contiene una cantidad de ingrediente no positiva.");
                }

                var needed = checked(totalDeductions.GetValueOrDefault(ingredient.Id) + converted.Value);
                totalDeductions[ingredient.Id] = needed;
                if (ingredient.CurrentStock < needed)
                {
                    throw new InvalidOperationException($"Stock insuficiente de {ingredient.Name}. Disponible: {ingredient.CurrentStock} {ingredient.Unit}");
                }

                perLineConsumptions[lineIndex].Add(new SaleStockConsumption
                {
                    IngredientId = ingredient.Id,
                    Quantity = converted.Value,
                    Unit = ingredient.Unit
                });
            }
        }

        var executionNow = DateTime.UtcNow;
        var normalizedClientAt = sale.ClientRecordedAt.HasValue
            ? GastroDbContext.NormalizeToUtc(sale.ClientRecordedAt.Value)
            : (DateTime?)null;
        var saleDate = sale.RecordedOffline && normalizedClientAt.HasValue
            ? normalizedClientAt.Value
            : executionNow;

        var storedSale = new Sale
        {
            BusinessId = businessId,
            BranchId = branchId,
            CashRegisterId = register.Id,
            Date = saleDate,
            CreatedByUserId = liveUser?.Id,
            CreatedByUsername = liveUser?.Username,
            Status = SaleStatus.Completed,
            IsStockConsumptionReliable = true,
            DiscountType = sale.DiscountType,
            DiscountValue = sale.DiscountValue,
            DiscountAuthorizedByUserId = sale.DiscountAuthorizedByUserId,
            DiscountAuthorizedByUsername = sale.DiscountAuthorizedByUsername,
            ClientOperationId = sale.ClientOperationId,
            RecordedOffline = sale.RecordedOffline,
            ClientRecordedAt = normalizedClientAt,
            Items = sale.Items.Select((item, idx) => new SaleItem
            {
                LineIndex = idx,
                HasStockConsumptionSnapshot = true,
                ProductId = item.ProductId,
                ProductName = item.ProductName,
                Price = item.Price,
                Quantity = item.Quantity,
                Notes = string.IsNullOrWhiteSpace(item.Notes) ? null : item.Notes.Trim(),
                SelectedOptionsSummary = string.IsNullOrWhiteSpace(item.SelectedOptionsSummary) ? null : item.SelectedOptionsSummary.Trim(),
                DiscountType = item.DiscountType,
                DiscountValue = item.DiscountValue,
                VatRate = products[item.ProductId].VatRate,
                StockConsumption = perLineConsumptions[idx]
            }).ToList(),
            Payments = sale.Payments.Select(p => new SalePayment
            {
                PaymentMethod = p.PaymentMethod,
                Amount = p.Amount,
                ReceivedAmount = p.ReceivedAmount
            }).ToList(),
            StockConsumption = perLineConsumptions.Values
                .SelectMany(list => list)
                .Select(c => new SaleStockConsumption
                {
                    IngredientId = c.IngredientId,
                    Quantity = c.Quantity,
                    Unit = c.Unit
                }).ToList()
        };

        db.Sales.Add(storedSale);
        await db.SaveChangesAsync(cancellationToken);

        foreach (var (ingredientId, deduction) in totalDeductions)
        {
            var ingredient = ingredients[ingredientId];
            var previous = ingredient.CurrentStock;
            var resulting = checked(previous - deduction);
            ingredient.CurrentStock = resulting;

            db.StockMovements.Add(new StockMovement
            {
                BusinessId = businessId,
                BranchId = branchId,
                IngredientId = ingredient.Id,
                Date = executionNow,
                Type = StockMovementType.SaleConsumption,
                Quantity = -deduction,
                Unit = ingredient.Unit,
                PreviousStock = previous,
                ResultingStock = resulting,
                UserId = liveUser?.Id,
                Username = liveUser?.Username,
                SaleId = storedSale.Id
            });
        }

        var cashAmount = storedSale.Payments.Where(p => p.PaymentMethod == PaymentMethod.Cash).Sum(p => p.Amount);
        if (cashAmount > 0m)
        {
            db.CashMovements.Add(new CashMovement
            {
                BusinessId = businessId,
                BranchId = branchId,
                CashRegisterId = register.Id,
                Date = executionNow,
                Type = CashMovementType.Sale,
                Amount = cashAmount,
                SaleId = storedSale.Id
            });
        }

        if (sale.ClientOperationId is Guid newOpId)
        {
            db.IdempotencyRecords.Add(new IdempotencyRecord
            {
                BusinessId = businessId,
                BranchId = branchId,
                OperationScope = ScopeSale,
                ClientOperationId = newOpId,
                PayloadHash = payloadHash,
                ResourceId = storedSale.Id,
                CreatedAtUtc = executionNow
            });
        }

        await db.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return storedSale;
    }

    public async Task<Sale> CancelSaleAsync(
        int businessId,
        int branchId,
        int saleId,
        string? reason,
        User? actor,
        CancellationToken cancellationToken = default)
    {
        var trimmedReason = reason?.Trim();
        if (string.IsNullOrWhiteSpace(trimmedReason))
        {
            throw new InvalidOperationException("Debe indicar un motivo de cancelación.");
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var liveUser = await EnsureLivePermissionAsync(db, businessId, actor, Permission.CancelOrRefundSale, cancellationToken, requireNonNull: true);
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);

        var sale = await db.Sales
            .Include(s => s.Items.OrderBy(i => i.LineIndex))
                .ThenInclude(i => i.StockConsumption)
            .Include(s => s.StockConsumption)
            .FirstOrDefaultAsync(s => s.BusinessId == businessId && s.BranchId == branchId && s.Id == saleId, cancellationToken)
            ?? throw new InvalidOperationException("La venta no existe.");

        if (sale.Status != SaleStatus.Completed)
        {
            throw new InvalidOperationException("La venta ya no está completada.");
        }

        var hasRefunds = await db.SaleRefunds
            .AsNoTracking()
            .AnyAsync(r => r.BusinessId == businessId && r.SaleId == saleId, cancellationToken);
        if (hasRefunds)
        {
            throw new InvalidOperationException("La venta tiene devoluciones registradas; no puede anularse.");
        }

        if (!sale.IsStockConsumptionReliable || sale.StockConsumption == null)
        {
            throw new InvalidOperationException("La venta no tiene un registro confiable de stock consumido.");
        }

        var ingredientIds = sale.StockConsumption.Select(c => c.IngredientId).Distinct().ToList();
        var ingredients = await db.Ingredients
            .Where(i => i.BusinessId == businessId && i.BranchId == branchId && ingredientIds.Contains(i.Id))
            .ToDictionaryAsync(i => i.Id, cancellationToken);

        var additions = new Dictionary<int, decimal>();
        foreach (var entry in sale.StockConsumption)
        {
            if (!ingredients.TryGetValue(entry.IngredientId, out var ingredient))
            {
                continue;
            }
            if (ingredient.Unit != entry.Unit)
            {
                throw new InvalidOperationException("El ingrediente cambió de unidad.");
            }
            additions[entry.IngredientId] = checked(additions.GetValueOrDefault(entry.IngredientId) + entry.Quantity);
        }

        var cashAmounts = await db.CashMovements
            .Where(m => m.BusinessId == businessId && m.SaleId == saleId && m.Type == CashMovementType.Sale)
            .Select(m => m.Amount)
            .ToListAsync(cancellationToken);
        var cashAmount = cashAmounts.Sum();
        var now = DateTime.UtcNow;
        if (cashAmount > 0m)
        {
            var openRegister = await db.CashRegisters
                .FirstOrDefaultAsync(r => r.BusinessId == businessId && r.BranchId == branchId && r.IsOpen, cancellationToken)
                ?? throw new InvalidOperationException("Debe haber una caja abierta para anular una venta cobrada en efectivo.");
            if (cashAmount > await GetExpectedCashAsync(db, openRegister, cancellationToken))
            {
                throw new InvalidOperationException("El monto supera el efectivo disponible en caja.");
            }

            db.CashMovements.Add(new CashMovement
            {
                BusinessId = businessId,
                BranchId = branchId,
                CashRegisterId = openRegister.Id,
                Date = now,
                Type = CashMovementType.SaleCancellation,
                Amount = cashAmount,
                SaleId = sale.Id,
                UserId = liveUser!.Id,
                Username = liveUser.Username,
                Reason = trimmedReason
            });
        }

        foreach (var (ingredientId, qty) in additions)
        {
            var ingredient = ingredients[ingredientId];
            var previous = ingredient.CurrentStock;
            var resulting = checked(previous + qty);
            ingredient.CurrentStock = resulting;

            db.StockMovements.Add(new StockMovement
            {
                BusinessId = businessId,
                BranchId = branchId,
                IngredientId = ingredient.Id,
                Date = now,
                Type = StockMovementType.SaleCancellationReturn,
                Quantity = qty,
                Unit = ingredient.Unit,
                PreviousStock = previous,
                ResultingStock = resulting,
                Reason = trimmedReason,
                UserId = liveUser!.Id,
                Username = liveUser.Username,
                SaleId = sale.Id
            });
        }

        sale.Status = SaleStatus.Cancelled;
        sale.CancellationReason = trimmedReason;
        sale.CancelledAt = now;
        sale.CancelledByUserId = liveUser!.Id;
        sale.CancelledByUsername = liveUser.Username;

        await db.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
        NormalizeLoadedSaleSnapshots(sale);
        return sale;
    }

    public async Task<SaleRefund> RefundSaleAsync(
        int businessId,
        int branchId,
        int saleId,
        string? reason,
        IEnumerable<SaleRefundLine>? lines,
        IEnumerable<SaleRefundPayment>? payments,
        User? actor,
        Guid? clientOperationId = null,
        CancellationToken cancellationToken = default)
    {
        if (clientOperationId == Guid.Empty)
        {
            throw new InvalidOperationException("El identificador de operación no puede ser vacío.");
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var liveUser = await EnsureLivePermissionAsync(db, businessId, actor, Permission.CancelOrRefundSale, cancellationToken, requireNonNull: true);
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);

        var lineInputs = (lines ?? Array.Empty<SaleRefundLine>()).ToList();
        var paymentInputs = (payments ?? Array.Empty<SaleRefundPayment>()).ToList();
        var payloadHash = OperationFingerprint.ForSaleRefund(saleId, reason, lineInputs, paymentInputs);

        if (clientOperationId is Guid opId)
        {
            var existingRecord = await db.IdempotencyRecords
                .AsNoTracking()
                .FirstOrDefaultAsync(r => r.BusinessId == businessId && r.OperationScope == ScopeRefund && r.ClientOperationId == opId, cancellationToken);
            if (existingRecord != null)
            {
                if (!string.Equals(existingRecord.PayloadHash, payloadHash, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("El identificador de operación ya fue utilizado para otra operación distinta.");
                }

                return await db.SaleRefunds
                    .AsNoTracking()
                    .Include(r => r.Lines)
                    .Include(r => r.Payments)
                    .FirstAsync(r => r.BusinessId == businessId && r.Id == existingRecord.ResourceId, cancellationToken);
            }
        }

        var trimmedReason = reason?.Trim();
        if (string.IsNullOrWhiteSpace(trimmedReason))
        {
            throw new InvalidOperationException("Debe indicar un motivo de devolución.");
        }

        var sale = await db.Sales
            .AsNoTracking()
            .Include(s => s.Items.OrderBy(i => i.LineIndex))
                .ThenInclude(i => i.StockConsumption)
            .Include(s => s.Payments)
            .FirstOrDefaultAsync(s => s.BusinessId == businessId && s.BranchId == branchId && s.Id == saleId, cancellationToken)
            ?? throw new InvalidOperationException("La venta no existe.");
        NormalizeLoadedSaleSnapshots(sale);

        if (sale.Status != SaleStatus.Completed)
        {
            throw new InvalidOperationException("La venta anulada no admite devoluciones.");
        }

        var priorRefunds = await db.SaleRefunds
            .AsNoTracking()
            .Include(r => r.Lines)
            .Include(r => r.Payments)
            .Where(r => r.BusinessId == businessId && r.SaleId == saleId)
            .ToListAsync(cancellationToken);

        if (lineInputs.Count == 0)
        {
            throw new InvalidOperationException("Debe indicar al menos una línea a devolver.");
        }

        var refundedUnits = new int[sale.Items.Count];
        foreach (var line in priorRefunds.SelectMany(r => r.Lines))
        {
            if (line.SaleItemIndex >= 0 && line.SaleItemIndex < refundedUnits.Length)
            {
                refundedUnits[line.SaleItemIndex] += line.Quantity;
            }
        }

        var seenLines = new HashSet<int>();
        var requestedUnits = new int[sale.Items.Count];
        var computedLines = new List<SaleRefundLine>();
        var saleSubtotal = sale.Subtotal;
        var saleTotal = sale.Total;

        foreach (var line in lineInputs)
        {
            if (line == null || line.SaleItemIndex < 0 || line.SaleItemIndex >= sale.Items.Count)
            {
                throw new InvalidOperationException("La línea a devolver no existe en la venta.");
            }
            if (!seenLines.Add(line.SaleItemIndex))
            {
                throw new InvalidOperationException("No se puede repetir una línea en la devolución.");
            }
            if (line.Quantity <= 0)
            {
                throw new InvalidOperationException("La cantidad a devolver debe ser un entero positivo.");
            }

            var saleItem = sale.Items[line.SaleItemIndex];
            if (line.Quantity > saleItem.Quantity - refundedUnits[line.SaleItemIndex])
            {
                throw new InvalidOperationException($"La cantidad supera las unidades pendientes de devolución de {saleItem.ProductName}.");
            }

            requestedUnits[line.SaleItemIndex] = line.Quantity;
            var amount = saleSubtotal == 0m
                ? 0m
                : Math.Round(saleItem.Subtotal * line.Quantity * saleTotal / (saleItem.Quantity * saleSubtotal), 2, MidpointRounding.AwayFromZero);

            computedLines.Add(new SaleRefundLine
            {
                SaleItemIndex = line.SaleItemIndex,
                Quantity = line.Quantity,
                Disposition = line.Disposition,
                Amount = amount
            });
        }

        var remaining = Math.Max(0m, saleTotal - priorRefunds.Sum(r => r.Total));
        var lineSum = computedLines.Sum(l => l.Amount);
        var coversEverything = Enumerable.Range(0, sale.Items.Count).All(i => sale.Items[i].Quantity - refundedUnits[i] - requestedUnits[i] == 0);
        var targetTotal = coversEverything ? remaining : Math.Min(lineSum, remaining);
        var diff = targetTotal - lineSum;
        if (diff > 0m)
        {
            computedLines.OrderByDescending(l => l.Amount).First().Amount += diff;
        }
        else if (diff < 0m)
        {
            foreach (var l in computedLines.OrderByDescending(l => l.Amount))
            {
                var cut = Math.Min(l.Amount, -diff);
                l.Amount -= cut;
                diff += cut;
                if (diff == 0m) break;
            }
        }

        var paidByMethod = sale.Payments.GroupBy(p => p.PaymentMethod).ToDictionary(g => g.Key, g => g.Sum(p => p.Amount));
        var refundedByMethod = priorRefunds.SelectMany(r => r.Payments).GroupBy(p => p.PaymentMethod).ToDictionary(g => g.Key, g => g.Sum(p => p.Amount));
        var seenMethods = new HashSet<PaymentMethod>();
        var validatedPayments = new List<SaleRefundPayment>();
        decimal paymentSum = 0m;

        foreach (var payment in paymentInputs)
        {
            if (payment == null || !Enum.IsDefined(payment.PaymentMethod))
            {
                throw new InvalidOperationException("El medio de pago de la devolución es inválido.");
            }
            if (!seenMethods.Add(payment.PaymentMethod))
            {
                throw new InvalidOperationException("No se puede repetir un medio de pago en la devolución.");
            }
            if (payment.Amount <= 0m)
            {
                throw new InvalidOperationException("Cada importe devuelto debe ser positivo.");
            }
            var cap = Math.Max(0m, paidByMethod.GetValueOrDefault(payment.PaymentMethod) - refundedByMethod.GetValueOrDefault(payment.PaymentMethod));
            if (payment.Amount > cap)
            {
                throw new InvalidOperationException($"El importe devuelto supera lo cobrado con ese medio que aún no se devolvió ({cap}).");
            }
            paymentSum = checked(paymentSum + payment.Amount);
            validatedPayments.Add(new SaleRefundPayment { PaymentMethod = payment.PaymentMethod, Amount = payment.Amount });
        }

        if (paymentSum != targetTotal)
        {
            throw new InvalidOperationException("La suma de los importes devueltos debe ser exactamente igual al total de la devolución.");
        }

        var additions = new Dictionary<int, decimal>();
        var restockLines = computedLines.Where(l => l.Disposition == RefundDisposition.Restock).ToList();
        if (restockLines.Count > 0)
        {
            foreach (var rl in restockLines)
            {
                var saleItem = sale.Items[rl.SaleItemIndex];
                if (!sale.IsStockConsumptionReliable || saleItem.StockConsumption == null)
                {
                    throw new InvalidOperationException($"La línea {saleItem.ProductName} no tiene registro de consumo de stock; sólo puede devolverse como merma.");
                }
                foreach (var entry in saleItem.StockConsumption)
                {
                    var qty = checked(entry.Quantity * rl.Quantity / saleItem.Quantity);
                    additions[entry.IngredientId] = checked(additions.GetValueOrDefault(entry.IngredientId) + qty);
                }
            }
        }

        var ingredients = additions.Count == 0
            ? new Dictionary<int, Ingredient>()
            : await db.Ingredients
                .Where(i => i.BusinessId == businessId && i.BranchId == branchId && additions.Keys.Contains(i.Id))
                .ToDictionaryAsync(i => i.Id, cancellationToken);

        foreach (var rl in restockLines)
        {
            var saleItem = sale.Items[rl.SaleItemIndex];
            foreach (var entry in saleItem.StockConsumption!)
            {
                if (!ingredients.TryGetValue(entry.IngredientId, out var ingredient)) continue;
                if (ingredient.Unit != entry.Unit)
                {
                    throw new InvalidOperationException("El ingrediente cambió de unidad.");
                }
            }
        }

        var openRegister = await db.CashRegisters
            .FirstOrDefaultAsync(r => r.BusinessId == businessId && r.BranchId == branchId && r.IsOpen, cancellationToken);
        var cashRefund = validatedPayments.Where(p => p.PaymentMethod == PaymentMethod.Cash).Sum(p => p.Amount);
        if (cashRefund > 0m)
        {
            if (openRegister == null)
            {
                throw new InvalidOperationException("Debe haber una caja abierta para devolver efectivo.");
            }
            var available = await GetExpectedCashAsync(db, openRegister, cancellationToken);
            if (cashRefund > available)
            {
                throw new InvalidOperationException("El monto supera el efectivo disponible en caja.");
            }
        }

        var now = DateTime.UtcNow;
        var storedRefund = new SaleRefund
        {
            BusinessId = businessId,
            BranchId = branchId,
            SaleId = sale.Id,
            Date = now,
            UserId = liveUser!.Id,
            Username = liveUser.Username,
            Reason = trimmedReason,
            CashRegisterId = openRegister?.Id,
            Lines = computedLines,
            Payments = validatedPayments,
            Total = targetTotal,
            ClientOperationId = clientOperationId
        };
        db.SaleRefunds.Add(storedRefund);
        await db.SaveChangesAsync(cancellationToken);

        foreach (var (ingredientId, qty) in additions)
        {
            if (!ingredients.TryGetValue(ingredientId, out var ingredient)) continue;
            var previous = ingredient.CurrentStock;
            var resulting = checked(previous + qty);
            ingredient.CurrentStock = resulting;

            db.StockMovements.Add(new StockMovement
            {
                BusinessId = businessId,
                BranchId = branchId,
                IngredientId = ingredient.Id,
                Date = now,
                Type = StockMovementType.RefundReturn,
                Quantity = qty,
                Unit = ingredient.Unit,
                PreviousStock = previous,
                ResultingStock = resulting,
                Reason = trimmedReason,
                UserId = liveUser.Id,
                Username = liveUser.Username,
                SaleId = sale.Id,
                RefundId = storedRefund.Id
            });
        }

        if (cashRefund > 0m)
        {
            db.CashMovements.Add(new CashMovement
            {
                BusinessId = businessId,
                BranchId = branchId,
                CashRegisterId = openRegister!.Id,
                Date = now,
                Type = CashMovementType.Refund,
                Amount = cashRefund,
                SaleId = sale.Id,
                UserId = liveUser.Id,
                Username = liveUser.Username,
                Reason = trimmedReason
            });
        }

        if (clientOperationId is Guid newOpId)
        {
            db.IdempotencyRecords.Add(new IdempotencyRecord
            {
                BusinessId = businessId,
                BranchId = branchId,
                OperationScope = ScopeRefund,
                ClientOperationId = newOpId,
                PayloadHash = payloadHash,
                ResourceId = storedRefund.Id,
                CreatedAtUtc = now
            });
        }

        await db.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return storedRefund;
    }

    public async Task<DailySummary> CloseRegisterAsync(
        int businessId,
        int branchId,
        CashCountRequest request,
        User? actor,
        CancellationToken cancellationToken = default)
    {
        if (request == null)
        {
            throw new InvalidOperationException("Debe indicar el arqueo de caja.");
        }
        if (request.ClientOperationId == Guid.Empty)
        {
            throw new InvalidOperationException("El identificador de operación no puede ser vacío.");
        }

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var liveUser = await EnsureLivePermissionAsync(db, businessId, actor, Permission.ManageCash, cancellationToken, requireNonNull: true);
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);

        var payloadHash = OperationFingerprint.ForCashClose(
            request.Review?.RegisterId ?? 0,
            (request.Lines ?? Array.Empty<CashCountLineInput>()).Select(l => (l.Denomination, l.Quantity)),
            request.Reason);

        if (request.ClientOperationId is Guid opId)
        {
            var existingRecord = await db.IdempotencyRecords
                .AsNoTracking()
                .FirstOrDefaultAsync(r => r.BusinessId == businessId && r.OperationScope == ScopeCashClose && r.ClientOperationId == opId, cancellationToken);
            if (existingRecord != null)
            {
                if (!string.Equals(existingRecord.PayloadHash, payloadHash, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("El identificador de operación ya fue utilizado para otra operación distinta.");
                }

                return await db.DailySummaries
                    .AsNoTracking()
                    .FirstAsync(s => s.BusinessId == businessId && s.CashRegisterId == existingRecord.ResourceId, cancellationToken);
            }
        }

        var register = await db.CashRegisters
            .FirstOrDefaultAsync(r => r.BusinessId == businessId && r.BranchId == branchId && r.IsOpen, cancellationToken)
            ?? throw new InvalidOperationException("No hay caja abierta");

        if (request.Review == null || request.Review.RegisterId != register.Id)
        {
            throw new InvalidOperationException("El arqueo no corresponde a la caja abierta.");
        }

        var currentReview = await BuildReviewAsync(db, register, cancellationToken);
        if (currentReview != request.Review)
        {
            throw new CashCountReviewOutdatedException(currentReview);
        }

        var builtLines = CashCountCalculator.Build(request.Lines);
        var counted = CashCountCalculator.Total(builtLines);
        var difference = checked(counted - currentReview.ExpectedAmount);
        var trimmedReason = request.Reason?.Trim();

        if (difference != 0m && string.IsNullOrWhiteSpace(trimmedReason))
        {
            throw new InvalidOperationException("Debe indicar un motivo para la diferencia.");
        }
        if (counted == 0m && !request.ZeroCountConfirmed)
        {
            throw new InvalidOperationException("Debe confirmar que el conteo de caja es cero.");
        }
        if (!request.Confirmed)
        {
            throw new InvalidOperationException("Debe confirmar el arqueo antes de cerrar la caja.");
        }

        var todayStart = DateTime.UtcNow.Date;
        var todayEnd = todayStart.AddDays(1);
        var todaySales = await db.Sales
            .AsNoTracking()
            .Include(s => s.Items)
            .Where(s => s.BusinessId == businessId && s.BranchId == branchId && s.Status == SaleStatus.Completed && s.Date >= todayStart && s.Date < todayEnd)
            .ToListAsync(cancellationToken);

        var topProduct = todaySales
            .SelectMany(s => s.Items)
            .GroupBy(i => i.ProductName)
            .Select(g => new { Name = g.Key, Quantity = g.Sum(i => i.Quantity) })
            .OrderByDescending(x => x.Quantity)
            .FirstOrDefault();

        var now = DateTime.UtcNow;
        register.FinalAmount = counted;
        register.ExpectedAmount = currentReview.ExpectedAmount;
        register.IsOpen = false;
        register.CloseDate = now;

        var count = new CashCount
        {
            BusinessId = businessId,
            BranchId = branchId,
            CashRegisterId = register.Id,
            CountedAt = now,
            UserId = liveUser!.Id,
            Username = liveUser.Username,
            Lines = builtLines,
            ExpectedAmount = currentReview.ExpectedAmount,
            CountedAmount = counted,
            Difference = difference,
            Reason = string.IsNullOrWhiteSpace(trimmedReason) ? null : trimmedReason,
            ClientOperationId = request.ClientOperationId
        };
        db.CashCounts.Add(count);

        var summary = new DailySummary
        {
            BusinessId = businessId,
            BranchId = branchId,
            Date = todayStart,
            TotalSales = todaySales.Sum(s => s.Total),
            SalesCount = todaySales.Count,
            TopProduct = topProduct?.Name ?? "Ninguno",
            TopProductQuantity = topProduct?.Quantity ?? 0,
            InitialCash = register.InitialAmount,
            FinalCash = counted,
            Difference = difference,
            CashRegisterId = register.Id
        };
        db.DailySummaries.Add(summary);

        if (request.ClientOperationId is Guid newOpId)
        {
            db.IdempotencyRecords.Add(new IdempotencyRecord
            {
                BusinessId = businessId,
                BranchId = branchId,
                OperationScope = ScopeCashClose,
                ClientOperationId = newOpId,
                PayloadHash = payloadHash,
                ResourceId = register.Id,
                CreatedAtUtc = now
            });
        }

        await db.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return summary;
    }

    private static async Task<CashCountReview> BuildReviewAsync(
        GastroDbContext db,
        CashRegister register,
        CancellationToken cancellationToken)
    {
        var movements = await db.CashMovements
            .AsNoTracking()
            .Where(m => m.BusinessId == register.BusinessId && m.CashRegisterId == register.Id)
            .Select(m => new { m.Id, m.Type, m.Amount })
            .ToListAsync(cancellationToken);

        var expected = movements.Aggregate(register.InitialAmount, (balance, m) => checked(balance +
            (m.Type == CashMovementType.Sale || m.Type == CashMovementType.Income ? m.Amount : -m.Amount)));

        return new CashCountReview(
            register.Id,
            expected,
            movements.Count,
            movements.Count == 0 ? 0 : movements.Max(m => m.Id));
    }

    private static async Task<decimal> GetExpectedCashAsync(
        GastroDbContext db,
        CashRegister register,
        CancellationToken cancellationToken)
    {
        var movements = await db.CashMovements
            .AsNoTracking()
            .Where(m => m.BusinessId == register.BusinessId && m.CashRegisterId == register.Id)
            .Select(m => new { m.Type, m.Amount })
            .ToListAsync(cancellationToken);

        return movements.Aggregate(register.InitialAmount, (balance, m) => checked(balance +
            (m.Type == CashMovementType.Sale || m.Type == CashMovementType.Income ? m.Amount : -m.Amount)));
    }

    private static async Task<User?> EnsureLivePermissionAsync(
        GastroDbContext db,
        int businessId,
        User? actor,
        Permission permission,
        CancellationToken cancellationToken,
        bool requireNonNull = false)
    {
        if (actor == null)
        {
            if (requireNonNull)
            {
                throw new UnauthorizedAccessException("Se requiere un usuario vigente.");
            }
            return null;
        }

        var live = await db.Users
            .AsNoTracking()
            .FirstOrDefaultAsync(u => u.Id == actor.Id && u.BusinessId == businessId, cancellationToken);

        if (live == null || !live.IsActive || !actor.IsActive
            || string.IsNullOrWhiteSpace(live.Username)
            || live.Username != actor.Username
            || live.PasswordHash != actor.PasswordHash
            || live.Role != actor.Role
            || !RolePermissions.HasPermission(live.Role, permission))
        {
            throw new UnauthorizedAccessException("Tu usuario no tiene permisos vigentes para realizar esta operación.");
        }

        return live;
    }

    internal static void NormalizeLoadedSaleSnapshots(Sale sale)
    {
        foreach (var item in sale.Items)
        {
            if (!item.HasStockConsumptionSnapshot)
            {
                item.StockConsumption = null;
            }
            else
            {
                item.StockConsumption ??= new List<SaleStockConsumption>();
            }
        }
    }
}
