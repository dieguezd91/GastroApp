using GastroApp.Models;

namespace GastroApp.Services;

/// <summary>Projects in-memory workspace entities to detached rows stamped with their tenant, ready to be stored.</summary>
internal static class WorkspaceSnapshotMapper
{
    public static ProductCategory ToCategory(ProductCategory c, int businessId) => new()
    {
        Id = c.Id,
        BusinessId = businessId,
        Name = (c.Name ?? string.Empty).Trim(),
        NormalizedName = (c.Name ?? string.Empty).Trim().ToLowerInvariant(),
        PreparationArea = c.PreparationArea,
        SkipsPreparation = c.SkipsPreparation
    };

    public static Ingredient ToIngredient(Ingredient i, int businessId, int branchId) => new()
    {
        Id = i.Id,
        BusinessId = businessId,
        BranchId = branchId,
        Name = i.Name ?? string.Empty,
        Unit = i.Unit ?? string.Empty,
        IsActive = i.IsActive,
        CurrentStock = i.CurrentStock,
        MinStock = i.MinStock,
        RecipeId = i.RecipeId
    };

    public static Recipe ToRecipe(Recipe r, int businessId) => new()
    {
        Id = r.Id,
        BusinessId = businessId,
        Name = r.Name ?? string.Empty,
        Yield = Math.Max(r.Yield, 1),
        WastePercent = r.WastePercent,
        CreatedAt = r.CreatedAt,
        TotalCost = r.TotalCost,
        UnitCost = r.UnitCost,
        HasUnknownCost = r.HasUnknownCost,
        LastCalculatedCost = r.LastCalculatedCost,
        LastCalculatedAt = r.LastCalculatedAt,
        CostIndicator = string.IsNullOrWhiteSpace(r.CostIndicator) ? "green" : r.CostIndicator,
        Ingredients = (r.Ingredients ?? []).Select(ri => new RecipeIngredient
        {
            RecipeId = r.Id,
            IngredientId = ri.IngredientId,
            IngredientName = ri.IngredientName ?? string.Empty,
            Quantity = ri.Quantity,
            Unit = ri.Unit ?? string.Empty,
            WastePercent = ri.WastePercent,
            UnitPrice = ri.UnitPrice,
            Subtotal = ri.Subtotal
        }).ToList()
    };

    public static Product ToProduct(Product p, int businessId) => new()
    {
        Id = p.Id,
        BusinessId = businessId,
        Name = p.Name ?? string.Empty,
        Price = p.Price,
        Cost = p.Cost,
        CategoryId = p.CategoryId,
        RecipeId = p.RecipeId,
        IsActive = p.IsActive,
        VatRate = p.VatRate,
        Description = p.Description,
        HiddenFromMenu = p.HiddenFromMenu,
        SoldIn = p.SoldIn,
        TakeawayPrice = p.TakeawayPrice,
        OptionGroups = ProductOptionRules.CloneGroups(p.OptionGroups)
            .Select(g =>
            {
                g.ProductId = p.Id;
                return g;
            })
            .ToList()
    };

    public static CashRegister ToCashRegister(CashRegister r, int businessId, int branchId) => new()
    {
        Id = r.Id,
        BusinessId = businessId,
        BranchId = branchId,
        PointName = r.PointName,
        OpenedByUserId = r.OpenedByUserId,
        OpenedByUsername = r.OpenedByUsername,
        HandoversJson = r.HandoversJson,
        OpenDate = r.OpenDate,
        InitialAmount = r.InitialAmount,
        FinalAmount = r.FinalAmount,
        IsOpen = r.IsOpen,
        CloseDate = r.CloseDate,
        ExpectedAmount = r.ExpectedAmount
    };

    public static Sale ToSale(Sale s, int businessId, int branchId) => new()
    {
        Id = s.Id,
        BusinessId = businessId,
        BranchId = branchId,
        CashRegisterId = s.CashRegisterId,
        Date = s.Date,
        CreatedByUserId = s.CreatedByUserId,
        CreatedByUsername = s.CreatedByUsername,
        Status = s.Status,
        CancellationReason = s.CancellationReason,
        CancelledAt = s.CancelledAt,
        CancelledByUserId = s.CancelledByUserId,
        CancelledByUsername = s.CancelledByUsername,
        IsStockConsumptionReliable = s.IsStockConsumptionReliable,
        DiscountType = s.DiscountType,
        DiscountValue = s.DiscountValue,
        DiscountAuthorizedByUserId = s.DiscountAuthorizedByUserId,
        DiscountAuthorizedByUsername = s.DiscountAuthorizedByUsername,
        ClientOperationId = s.ClientOperationId,
        RecordedOffline = s.RecordedOffline,
        ClientRecordedAt = s.ClientRecordedAt,
        ReceiptPrintCount = s.ReceiptPrintCount,
        LastReceiptPrintedAtUtc = s.LastReceiptPrintedAtUtc,
        LastReceiptPrintedByUsername = s.LastReceiptPrintedByUsername,
        AccountId = s.AccountId,
        Channel = s.Channel,
        Items = (s.Items ?? []).Select((item, idx) => new SaleItem
        {
            SaleId = s.Id,
            LineIndex = idx,
            HasStockConsumptionSnapshot = item.StockConsumption != null,
            OrderLineId = item.OrderLineId,
            ProductId = item.ProductId,
            ProductName = item.ProductName ?? string.Empty,
            Price = item.Price,
            Quantity = item.Quantity,
            Notes = item.Notes,
            SelectedOptionsSummary = item.SelectedOptionsSummary,
            DiscountType = item.DiscountType,
            DiscountValue = item.DiscountValue,
            VatRate = item.VatRate,
            UnitCost = item.UnitCost,
            StockConsumption = item.StockConsumption?.Select(c => new SaleStockConsumption
            {
                IngredientId = c.IngredientId,
                Quantity = c.Quantity,
                Unit = c.Unit ?? string.Empty
            }).ToList() ?? new List<SaleStockConsumption>()
        }).ToList(),
        Payments = (s.Payments ?? []).Select(p => new SalePayment
        {
            SaleId = s.Id,
            PaymentMethod = p.PaymentMethod,
            Amount = p.Amount,
            ReceivedAmount = p.ReceivedAmount,
            TipAmount = p.TipAmount
        }).ToList(),
        StockConsumption = s.StockConsumption?.Select(c => new SaleStockConsumption
        {
            SaleId = s.Id,
            IngredientId = c.IngredientId,
            Quantity = c.Quantity,
            Unit = c.Unit ?? string.Empty
        }).ToList() ?? new List<SaleStockConsumption>()
    };

    public static SaleRefund ToSaleRefund(SaleRefund r, int businessId, int branchId) => new()
    {
        Id = r.Id,
        BusinessId = businessId,
        BranchId = branchId,
        SaleId = r.SaleId,
        Date = r.Date,
        UserId = r.UserId,
        Username = r.Username ?? string.Empty,
        Reason = r.Reason ?? string.Empty,
        CashRegisterId = r.CashRegisterId,
        Total = r.Total,
        ClientOperationId = r.ClientOperationId,
        Lines = (r.Lines ?? []).Select(l => new SaleRefundLine
        {
            SaleRefundId = r.Id,
            SaleItemIndex = l.SaleItemIndex,
            Quantity = l.Quantity,
            Disposition = l.Disposition,
            Amount = l.Amount
        }).ToList(),
        Payments = (r.Payments ?? []).Select(p => new SaleRefundPayment
        {
            SaleRefundId = r.Id,
            PaymentMethod = p.PaymentMethod,
            Amount = p.Amount
        }).ToList()
    };

    public static FiscalDocument ToFiscalDocument(FiscalDocument f, int businessId, int branchId) => new()
    {
        Id = f.Id,
        BusinessId = businessId,
        BranchId = branchId,
        SaleId = f.SaleId,
        SaleRefundId = f.SaleRefundId,
        DocumentKind = f.DocumentKind,
        VoucherType = f.VoucherType,
        PointOfSale = f.PointOfSale,
        VoucherNumber = f.VoucherNumber,
        SentVoucherNumber = f.SentVoucherNumber,
        IssuedOn = f.IssuedOn,
        Status = f.Status,
        CustomerDocType = f.CustomerDocType,
        CustomerDocNumber = f.CustomerDocNumber ?? "0",
        CustomerName = f.CustomerName ?? "Consumidor Final",
        CustomerVatCondition = f.CustomerVatCondition,
        NetAmount = f.NetAmount,
        VatAmount = f.VatAmount,
        TotalAmount = f.TotalAmount,
        Cae = f.Cae,
        CaeExpiresAt = f.CaeExpiresAt,
        ArcaQrUrl = f.ArcaQrUrl,
        ErrorMessage = f.ErrorMessage,
        AttemptsCount = f.AttemptsCount,
        RequestedByUserId = f.RequestedByUserId,
        RequestedByUsername = f.RequestedByUsername,
        CreatedAtUtc = f.CreatedAtUtc,
        AuthorizedAtUtc = f.AuthorizedAtUtc,
        LastAttemptAtUtc = f.LastAttemptAtUtc,
        ClientOperationId = f.ClientOperationId == Guid.Empty ? Guid.NewGuid() : f.ClientOperationId
    };

    public static CashMovement ToCashMovement(CashMovement m, int businessId, int branchId) => new()
    {
        Id = m.Id,
        BusinessId = businessId,
        BranchId = branchId,
        CashRegisterId = m.CashRegisterId,
        Date = m.Date,
        Type = m.Type,
        Amount = m.Amount,
        SaleId = m.SaleId,
        UserId = m.UserId,
        Username = m.Username,
        Reason = m.Reason,
        ClientOperationId = m.ClientOperationId
    };

    public static AccountPayment ToAccountPayment(AccountPayment p, int businessId, int branchId) => new()
    {
        Id = p.Id,
        BusinessId = businessId,
        BranchId = branchId,
        AccountId = p.AccountId,
        ClientOperationId = p.ClientOperationId,
        PaymentMethod = p.PaymentMethod,
        Amount = p.Amount,
        ReceivedAmount = p.ReceivedAmount,
        TipAmount = p.TipAmount,
        CashRegisterId = p.CashRegisterId,
        Date = p.Date,
        UserId = p.UserId,
        Username = p.Username,
        SaleId = p.SaleId,
        VoidedAt = p.VoidedAt
    };

    public static CashCount ToCashCount(CashCount c, int businessId, int branchId) => new()
    {
        BusinessId = businessId,
        BranchId = branchId,
        CashRegisterId = c.CashRegisterId,
        CountedAt = c.CountedAt,
        UserId = c.UserId,
        Username = c.Username ?? string.Empty,
        ExpectedAmount = c.ExpectedAmount,
        CountedAmount = c.CountedAmount,
        Difference = c.Difference,
        Reason = c.Reason,
        ClientOperationId = c.ClientOperationId,
        Lines = (c.Lines ?? []).Select(l => new CashCountLine
        {
            Denomination = l.Denomination,
            Quantity = l.Quantity,
            Subtotal = l.Subtotal
        }).ToList()
    };

    public static DailySummary ToDailySummary(DailySummary s, int businessId, int branchId) => new()
    {
        BusinessId = businessId,
        BranchId = branchId,
        Date = s.Date,
        TotalSales = s.TotalSales,
        SalesCount = s.SalesCount,
        TopProduct = s.TopProduct ?? string.Empty,
        TopProductQuantity = s.TopProductQuantity,
        InitialCash = s.InitialCash,
        FinalCash = s.FinalCash,
        Difference = s.Difference,
        CashRegisterId = s.CashRegisterId
    };

    public static StockCount ToStockCount(StockCount c, int businessId, int branchId) => new()
    {
        Id = c.Id,
        BusinessId = businessId,
        BranchId = branchId,
        Date = c.Date,
        UserId = c.UserId,
        Username = c.Username ?? string.Empty,
        Notes = c.Notes,
        AdjustedLineCount = c.AdjustedLineCount,
        Lines = (c.Lines ?? []).Select(l => new StockCountLine
        {
            StockCountId = c.Id,
            IngredientId = l.IngredientId,
            IngredientName = l.IngredientName ?? string.Empty,
            Unit = l.Unit ?? string.Empty,
            ExpectedStock = l.ExpectedStock,
            CountedStock = l.CountedStock,
            Difference = l.Difference,
            Reason = l.Reason
        }).ToList()
    };

    public static StockMovement ToStockMovement(StockMovement m, int businessId, int branchId) => new()
    {
        Id = m.Id,
        BusinessId = businessId,
        BranchId = branchId,
        IngredientId = m.IngredientId,
        Date = m.Date,
        Type = m.Type,
        Quantity = m.Quantity,
        Unit = m.Unit ?? string.Empty,
        PreviousStock = m.PreviousStock,
        ResultingStock = m.ResultingStock,
        Reason = m.Reason,
        WasteCategory = m.WasteCategory,
        UserId = m.UserId,
        Username = m.Username,
        SaleId = m.SaleId,
        RefundId = m.RefundId,
        InvoiceId = m.InvoiceId,
        StockCountId = m.StockCountId,
        OrderLineId = m.OrderLineId,
        ProductionOrderId = m.ProductionOrderId
    };

    public static ProductionOrder ToProductionOrder(ProductionOrder o, int businessId, int branchId) => new()
    {
        Id = o.Id,
        BusinessId = businessId,
        BranchId = branchId,
        ClientOperationId = o.ClientOperationId,
        RecipeId = o.RecipeId,
        Name = o.Name,
        IngredientId = o.IngredientId,
        Day = o.Day,
        Quantity = o.Quantity,
        Obtained = o.Obtained,
        Cost = o.Cost,
        Notes = o.Notes,
        CreatedAt = o.CreatedAt,
        UserId = o.UserId,
        Username = o.Username,
        FinishedAt = o.FinishedAt,
        FinishedBy = o.FinishedBy,
        CancelledAt = o.CancelledAt
    };

    public static IEnumerable<RecipeSubRecipe> ToSubRecipes(Recipe r, IReadOnlySet<int> validRecipeIds) =>
        (r.SubRecipes ?? [])
            .Where(sr => sr != null && sr.SubRecipeId != r.Id && validRecipeIds.Contains(sr.SubRecipeId))
            .Select(sr => new RecipeSubRecipe
            {
                RecipeId = r.Id,
                SubRecipeId = sr.SubRecipeId,
                SubRecipeName = sr.SubRecipeName ?? string.Empty,
                Quantity = sr.Quantity,
                WastePercent = sr.WastePercent,
                UnitCost = sr.UnitCost,
                Subtotal = sr.Subtotal
            });

    // A replacement link is kept only when the replaced invoice is stored too.
    public static Invoice ToInvoice(Invoice inv, int businessId, int branchId, IReadOnlySet<int> storedInvoiceIds) => new()
    {
        Id = inv.Id,
        BusinessId = businessId,
        BranchId = branchId,
        Date = inv.Date,
        SupplierId = inv.SupplierId,
        InvoiceNumber = inv.InvoiceNumber ?? string.Empty,
        Notes = inv.Notes ?? string.Empty,
        Type = inv.Type,
        Legend = inv.Legend,
        ContainedVat = inv.ContainedVat,
        Status = inv.Status,
        CancelledAt = inv.CancelledAt,
        CancelledByUserId = inv.CancelledByUserId,
        CancelledByUsername = inv.CancelledByUsername,
        CancellationReason = inv.CancellationReason,
        ReplacesInvoiceId = inv.ReplacesInvoiceId.HasValue && storedInvoiceIds.Contains(inv.ReplacesInvoiceId.Value)
            ? inv.ReplacesInvoiceId
            : null,
        Items = (inv.Items ?? []).Select(item => new InvoiceItem
        {
            InvoiceId = inv.Id,
            IngredientId = item.IngredientId,
            IngredientName = item.IngredientName ?? string.Empty,
            Quantity = item.Quantity,
            Unit = item.Unit ?? string.Empty,
            UnitPrice = item.UnitPrice,
            VatRate = item.VatRate
        }).ToList(),
        OtherTaxes = (inv.OtherTaxes ?? []).Select(t => new InvoiceTax
        {
            InvoiceId = inv.Id,
            Kind = t.Kind,
            Detail = t.Detail ?? string.Empty,
            Amount = t.Amount
        }).ToList()
    };

    public static Supplier ToSupplier(Supplier src, int businessId) => new()
    {
        Id = src.Id,
        BusinessId = businessId,
        Name = src.Name ?? string.Empty,
        Cuit = src.Cuit ?? string.Empty,
        TaxCondition = src.TaxCondition
    };

    public static User ToUser(User src, int businessId, int branchId)
    {
        var user = new User
        {
            Id = src.Id,
            BusinessId = businessId,
            CreatedAtUtc = src.CreatedAtUtc == default ? DateTime.UtcNow : src.CreatedAtUtc
        };
        ApplyUser(user, src, branchId);
        return user;
    }

    // Keeps the stored creation date and, when the snapshot has none, the stored default branch.
    public static void ApplyUser(User target, User src, int branchId)
    {
        target.Username = src.Username.Trim();
        target.NormalizedUsername = target.Username.ToLowerInvariant();
        target.DisplayName = src.DisplayName ?? string.Empty;
        target.PasswordHash = src.PasswordHash ?? string.Empty;
        target.PinHash = src.PinHash;
        target.Role = src.Role;
        target.IsActive = src.IsActive;
        target.DefaultBranchId = src.DefaultBranchId ?? target.DefaultBranchId ?? branchId;
    }
}
