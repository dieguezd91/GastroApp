using GastroApp.Models;

namespace GastroApp.Services;

/// <summary>Builds a rich, deterministic Argentine gastronomic workspace snapshot for the public demo tenant.</summary>
public static class DemoSeedBuilder
{
    public static void Populate(DataStorageService target, IReadOnlyList<User> baseUsers, DateTime utcNow)
    {
        var now = BusinessClock.FromUtc(utcNow);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(baseUsers);

        target.Users = baseUsers
            .Select(u => new User
            {
                Id = u.Id,
                BusinessId = u.BusinessId,
                DefaultBranchId = u.DefaultBranchId,
                Username = u.Username,
                NormalizedUsername = u.NormalizedUsername,
                DisplayName = u.DisplayName,
                PasswordHash = u.PasswordHash,
                PinHash = u.PinHash,
                Role = u.Role,
                IsActive = u.IsActive,
                CreatedAtUtc = u.CreatedAtUtc
            })
            .ToList();

        var owner = target.Users.FirstOrDefault(u => u.Role == UserRole.Owner) ?? target.Users.First();
        var cashier = target.Users.FirstOrDefault(u => u.Role != UserRole.Owner) ?? owner;

        // 1. Business settings (Responsable Inscripto + full operational config + simulated ARCA settings)
        target.BusinessSettings.TaxCondition = TaxCondition.ResponsableInscripto;
        target.BusinessSettings.Operational = new BusinessOperationalSettings
        {
            CommercialName = "Mandil Bistró",
            Address = "Av. Corrientes 1420, CABA",
            Phone = "+54 11 4555-0190",
            EnableCounter = true,
            EnableSalon = false,
            EnablePickupDelivery = true,
            EnableProduction = false,
            EnabledPaymentMethods =
            [
                PaymentMethod.Cash,
                PaymentMethod.DebitCard,
                PaymentMethod.CreditCard,
                PaymentMethod.Transfer,
                PaymentMethod.MercadoPago
            ],
            PaymentMethodFees =
            [
                new PaymentMethodFeeRule { PaymentMethod = PaymentMethod.DebitCard, PercentageFee = 1.5m },
                new PaymentMethodFeeRule { PaymentMethod = PaymentMethod.CreditCard, PercentageFee = 3.5m },
                new PaymentMethodFeeRule { PaymentMethod = PaymentMethod.MercadoPago, PercentageFee = 4.1m }
            ],
            ChannelFees =
            [
                new SalesChannelFeeRule { Channel = SalesChannel.DeliveryApp, Label = "Apps de delivery", PercentageFee = 18m }
            ],
            RequireSupervisorPinForDiscounts = true,
            MaxCashierDiscountPercent = 10m,
            DefaultOpeningCash = 50000m,
            PaperWidth = PrinterPaperWidth.Thermal80mm,
            ReceiptFooterNote = "Gracias por tu visita · Demo interactiva de Mandil",
            ArcaEmitterCuit = DemoOptions.DemoCuit,
            ArcaPointOfSale = 1,
            ArcaEnvironment = ArcaEnvironment.Homologation,
            ArcaAutoQueueOnSale = false
        };

        // 2. Categories
        var catCafe = AddCategory(target, "Cafetería");
        var catPasteleria = AddCategory(target, "Pastelería");
        var catAlmuerzos = AddCategory(target, "Sandwiches y Almuerzos");
        var catBebidas = AddCategory(target, "Bebidas");

        // 3. Ingredients (14 realistic items including 1 low-stock and 1 out-of-stock for dashboard alerts)
        var ingCafe = AddIngredient(target, "Café en grano especialidad", "kg", currentStock: 6.5m, minStock: 2m);
        var ingLecheEntera = AddIngredient(target, "Leche entera", "lt", currentStock: 18m, minStock: 6m);
        var ingLecheAlmendras = AddIngredient(target, "Leche de almendras", "lt", currentStock: 1.5m, minStock: 3m);
        var ingHarina = AddIngredient(target, "Harina 0000", "kg", currentStock: 14m, minStock: 5m);
        var ingManteca = AddIngredient(target, "Manteca", "kg", currentStock: 4.5m, minStock: 2m);
        var ingAzucar = AddIngredient(target, "Azúcar", "kg", currentStock: 8m, minStock: 3m);
        var ingHuevos = AddIngredient(target, "Huevos", "unidad", currentStock: 60m, minStock: 24m);
        var ingCiabatta = AddIngredient(target, "Pan ciabatta artesanal", "unidad", currentStock: 24m, minStock: 8m);
        var ingJamon = AddIngredient(target, "Jamón cocido natural", "kg", currentStock: 3.2m, minStock: 1m);
        var ingQueso = AddIngredient(target, "Queso tybo", "kg", currentStock: 3.8m, minStock: 1.2m);
        var ingCarne = AddIngredient(target, "Medallón carne blend 160g", "unidad", currentStock: 28m, minStock: 10m);
        var ingPanBurger = AddIngredient(target, "Pan brioche hamburguesa", "unidad", currentStock: 28m, minStock: 10m);
        var ingCheddar = AddIngredient(target, "Queso cheddar feteado", "kg", currentStock: 2.4m, minStock: 0.8m);
        var ingNaranja = AddIngredient(target, "Naranja para jugo", "kg", currentStock: 0m, minStock: 5m);

        // 4. Suppliers (valid Argentine Mod-11 CUITs)
        var supCafe = AddSupplier(target, "Tostadores del Sur S.A.", "30712345671", TaxCondition.ResponsableInscripto);
        var supLacteos = AddSupplier(target, "Distribuidora Láctea Pampeana S.R.L.", "30714567892", TaxCondition.ResponsableInscripto);
        var supPan = AddSupplier(target, "Panadería Artesanal Don Pedro", "20284561237", TaxCondition.Monotributista);

        // 5. Purchase invoices (Invoice 1 older baseline, Invoice 2 recent price spike on Coffee/Manteca, Invoice 3 Factura C)
        var inv1Date = now.AddDays(-10);
        var inv2Date = now.AddDays(-2);
        var inv3Date = now.AddDays(-1);

        var inv1 = AddInvoice(
            target,
            inv1Date,
            supCafe.Id,
            "A-0002-00004120",
            InvoiceType.A,
            "Compra quincenal de café e insumos secos",
            [
                Line(ingCafe, 5m, 18500m, 21m),
                Line(ingHarina, 15m, 1100m, 10.5m),
                Line(ingAzucar, 10m, 1250m, 21m),
                Line(ingManteca, 4m, 6800m, 21m),
                Line(ingCarne, 20m, 2100m, 10.5m)
            ]);

        var inv2 = AddInvoice(
            target,
            inv2Date,
            supLacteos.Id,
            "A-0004-00011890",
            InvoiceType.A,
            "Reposición semanal lácteos, fiambres y ajuste de café",
            [
                Line(ingCafe, 4m, 24500m, 21m),     // +32% price increase alert
                Line(ingLecheEntera, 24m, 1350m, 21m),
                Line(ingLecheAlmendras, 6m, 2900m, 21m),
                Line(ingManteca, 4m, 9200m, 21m),   // +35% price increase alert
                Line(ingHuevos, 90m, 220m, 21m),
                Line(ingJamon, 4m, 9800m, 21m),
                Line(ingQueso, 4m, 8600m, 21m),
                Line(ingCheddar, 3m, 9400m, 21m),
                Line(ingCarne, 30m, 3400m, 10.5m)   // +61% price increase -> drives Hamburguesa cost spike
            ]);

        var inv3 = AddInvoice(
            target,
            inv3Date,
            supPan.Id,
            "C-0001-00000512",
            InvoiceType.C,
            "Panificados artesanales del día",
            [
                Line(ingCiabatta, 30m, 950m, null),
                Line(ingPanBurger, 30m, 850m, null)
            ]);

        // Initial purchase stock movements for recent invoices
        AddPurchaseMovements(target, inv2, inv2Date, owner);
        AddPurchaseMovements(target, inv3, inv3Date, owner);

        // 6. Recipes (including sub-recipe, waste %, and cost-spike alert on Hamburguesa Bistró)
        var invoiceSvc = new InvoiceService(target);
        var recipeSvc = new RecipeService(target, invoiceSvc);

        var recMasaBase = new Recipe
        {
            Id = target.GetNextRecipeId(),
            Name = "Masa de Croissant Base",
            Yield = 24,
            WastePercent = 8m,
            CreatedAt = now.AddDays(-9),
            Ingredients =
            [
                RecIng(ingHarina, 1.2m),
                RecIng(ingManteca, 0.55m),
                RecIng(ingAzucar, 0.18m),
                RecIng(ingLecheEntera, 0.45m),
                RecIng(ingHuevos, 3m)
            ]
        };
        target.Recipes.Add(recMasaBase);
        recipeSvc.CalculateCosts(recMasaBase);

        var recMedialunas = new Recipe
        {
            Id = target.GetNextRecipeId(),
            Name = "Medialunas de Manteca (x3)",
            Yield = 1,
            WastePercent = 5m,
            CreatedAt = now.AddDays(-9),
            Ingredients =
            [
                RecIng(ingAzucar, 0.04m)
            ],
            SubRecipes =
            [
                new RecipeSubRecipe
                {
                    SubRecipeId = recMasaBase.Id,
                    SubRecipeName = recMasaBase.Name,
                    Quantity = 3m,
                    WastePercent = 0m
                }
            ]
        };
        target.Recipes.Add(recMedialunas);
        recipeSvc.CalculateCosts(recMedialunas);

        var recLatte = new Recipe
        {
            Id = target.GetNextRecipeId(),
            Name = "Café Latte",
            Yield = 1,
            WastePercent = 4m,
            CreatedAt = now.AddDays(-8),
            Ingredients =
            [
                RecIng(ingCafe, 0.018m),
                RecIng(ingLecheEntera, 0.22m)
            ]
        };
        target.Recipes.Add(recLatte);
        recipeSvc.CalculateCosts(recLatte);

        var recCapuccino = new Recipe
        {
            Id = target.GetNextRecipeId(),
            Name = "Capuccino",
            Yield = 1,
            WastePercent = 4m,
            CreatedAt = now.AddDays(-8),
            Ingredients =
            [
                RecIng(ingCafe, 0.018m),
                RecIng(ingLecheEntera, 0.18m),
                RecIng(ingAzucar, 0.01m)
            ]
        };
        target.Recipes.Add(recCapuccino);
        recipeSvc.CalculateCosts(recCapuccino);

        var recTostado = new Recipe
        {
            Id = target.GetNextRecipeId(),
            Name = "Tostado Ciabatta JyQ",
            Yield = 1,
            WastePercent = 2m,
            CreatedAt = now.AddDays(-7),
            Ingredients =
            [
                RecIng(ingCiabatta, 1m),
                RecIng(ingJamon, 0.09m),
                RecIng(ingQueso, 0.09m),
                RecIng(ingManteca, 0.015m)
            ]
        };
        target.Recipes.Add(recTostado);
        recipeSvc.CalculateCosts(recTostado);

        var recBurger = new Recipe
        {
            Id = target.GetNextRecipeId(),
            Name = "Hamburguesa Bistró",
            Yield = 1,
            WastePercent = 3m,
            CreatedAt = now.AddDays(-7),
            Ingredients =
            [
                RecIng(ingPanBurger, 1m),
                RecIng(ingCarne, 1m),
                RecIng(ingCheddar, 0.04m)
            ]
        };
        target.Recipes.Add(recBurger);
        // Set prior baseline cost lower before recalculation so CostIndicator triggers "red" (+30% variation alert)
        recBurger.LastCalculatedCost = 2900m;
        recipeSvc.CalculateCosts(recBurger);

        // 7. Products (10 items across 4 categories, with variants/add-ons, mixed VAT rates 21% / 10.5%, and 1 low-margin item)
        var prodLatte = AddProduct(target, "Café Latte", 4200m, recLatte.UnitCost, catCafe.Id, recLatte.Id, 21m,
        [
            new ProductOptionGroup
            {
                Name = "Tamaño",
                IsRequired = true,
                AllowMultiple = false,
                MaxSelections = 1,
                SortOrder = 0,
                Options =
                [
                    new ProductOptionItem { Name = "Mediano (240 ml)", PriceDelta = 0m, SortOrder = 0, IsActive = true },
                    new ProductOptionItem { Name = "Grande (360 ml)", PriceDelta = 600m, SortOrder = 1, IsActive = true }
                ]
            },
            new ProductOptionGroup
            {
                Name = "Leche",
                IsRequired = true,
                AllowMultiple = false,
                MaxSelections = 1,
                SortOrder = 1,
                Options =
                [
                    new ProductOptionItem { Name = "Entera", PriceDelta = 0m, SortOrder = 0, IsActive = true },
                    new ProductOptionItem { Name = "Leche de almendras", PriceDelta = 500m, SortOrder = 1, IsActive = true }
                ]
            },
            new ProductOptionGroup
            {
                Name = "Extras",
                IsRequired = false,
                AllowMultiple = true,
                MaxSelections = 2,
                SortOrder = 2,
                Options =
                [
                    new ProductOptionItem { Name = "Extra shot espresso", PriceDelta = 700m, SortOrder = 0, IsActive = true },
                    new ProductOptionItem { Name = "Syrup vainilla", PriceDelta = 450m, SortOrder = 1, IsActive = true }
                ]
            }
        ]);

        var prodEspresso = AddProduct(target, "Espresso Doble", 3400m, Math.Round(ingCafeCost(inv2) * 0.018m, 2), catCafe.Id, null, 21m);
        var prodCapuccino = AddProduct(target, "Capuccino", 4600m, recCapuccino.UnitCost, catCafe.Id, recCapuccino.Id, 21m);
        var prodMedialunas = AddProduct(target, "Medialunas de Manteca (x3)", 3900m, recMedialunas.UnitCost, catPasteleria.Id, recMedialunas.Id, 10.5m);
        var prodCroissant = AddProduct(target, "Croissant Relleno JyQ", 5200m, 1950m, catPasteleria.Id, null, 10.5m);
        var prodBudin = AddProduct(target, "Porción Budín de Limón", 3800m, 1180m, catPasteleria.Id, null, 10.5m);
        var prodTostado = AddProduct(target, "Tostado Ciabatta JyQ", 6800m, recTostado.UnitCost, catAlmuerzos.Id, recTostado.Id, 21m);

        // Low-margin product (<30% margin) to demonstrate margin alert on dashboard
        var prodBurger = AddProduct(target, "Hamburguesa Bistró", 5900m, recBurger.UnitCost, catAlmuerzos.Id, recBurger.Id, 21m,
        [
            new ProductOptionGroup
            {
                Name = "Punto de cocción",
                IsRequired = true,
                AllowMultiple = false,
                MaxSelections = 1,
                SortOrder = 0,
                Options =
                [
                    new ProductOptionItem { Name = "A punto", PriceDelta = 0m, SortOrder = 0, IsActive = true },
                    new ProductOptionItem { Name = "Bien cocida", PriceDelta = 0m, SortOrder = 1, IsActive = true }
                ]
            },
            new ProductOptionGroup
            {
                Name = "Adicionales",
                IsRequired = false,
                AllowMultiple = true,
                MaxSelections = 2,
                SortOrder = 1,
                Options =
                [
                    new ProductOptionItem { Name = "Huevo a la plancha", PriceDelta = 900m, SortOrder = 0, IsActive = true },
                    new ProductOptionItem { Name = "Doble cheddar", PriceDelta = 1100m, SortOrder = 1, IsActive = true }
                ]
            }
        ]);

        var prodAgua = AddProduct(target, "Agua sin gas 500 ml", 2400m, 750m, catBebidas.Id, null, 21m);
        var prodLimonada = AddProduct(target, "Limonada con menta y jengibre", 3900m, 920m, catBebidas.Id, null, 21m);

        // 8. Waste adjustment + StockCount completed yesterday
        AddWasteMovement(target, ingLecheEntera, -0.5m, now.AddDays(-1).AddHours(-2), owner, "Caída de jarra en barra");
        AddCompletedStockCount(target, now.AddDays(-1).AddHours(-1), owner, ingAzucar, expected: 8.4m, counted: 8m, "Ajuste de conteo semanal");

        // 9. Cash Registers: Yesterday (Closed + Arqueo + Summary) & Today (Open + Mixed Sales + Refund + ARCA)
        var yesterdayOpen = now.AddDays(-1).AddHours(-8);
        var yesterdayClose = now.AddDays(-1).AddHours(-1);

        var regYesterday = new CashRegister
        {
            Id = target.GetNextCashRegisterId(),
            OpenDate = yesterdayOpen,
            CloseDate = yesterdayClose,
            InitialAmount = 40000m,
            ExpectedAmount = 52600m,
            FinalAmount = 52600m,
            IsOpen = false
        };
        target.CashRegisters.Add(regYesterday);

        var ySale1 = AddSeededSale(
            target,
            regYesterday.Id,
            yesterdayOpen.AddHours(2),
            owner,
            [(prodLatte, 2, null, null, null), (prodMedialunas, 2, null, null, null)],
            [(PaymentMethod.Cash, 16200m, 20000m)]);

        var ySale2 = AddSeededSale(
            target,
            regYesterday.Id,
            yesterdayOpen.AddHours(4),
            cashier,
            [(prodTostado, 2, null, null, null), (prodLimonada, 2, null, null, null)],
            [(PaymentMethod.MercadoPago, 21400m, null)]);

        target.CashMovements.Add(new CashMovement
        {
            Id = target.GetNextCashMovementId(),
            CashRegisterId = regYesterday.Id,
            Date = yesterdayOpen.AddHours(3),
            Type = CashMovementType.Expense,
            Amount = 3600m,
            UserId = owner.Id,
            Username = owner.Username,
            Reason = "Compra de hielo y servilletas"
        });

        target.CashCounts.Add(new CashCount
        {
            CashRegisterId = regYesterday.Id,
            CountedAt = yesterdayClose,
            UserId = owner.Id,
            Username = owner.Username,
            ExpectedAmount = 52600m,
            CountedAmount = 52600m,
            Difference = 0m,
            Lines =
            [
                new CashCountLine { Denomination = 10000m, Quantity = 4, Subtotal = 40000m },
                new CashCountLine { Denomination = 2000m, Quantity = 5, Subtotal = 10000m },
                new CashCountLine { Denomination = 1000m, Quantity = 2, Subtotal = 2000m },
                new CashCountLine { Denomination = 200m, Quantity = 3, Subtotal = 600m }
            ]
        });

        target.Summaries.Add(new DailySummary
        {
            Date = yesterdayClose,
            CashRegisterId = regYesterday.Id,
            TotalSales = ySale1.Total + ySale2.Total,
            SalesCount = 2,
            TopProduct = prodLatte.Name,
            TopProductQuantity = 2,
            InitialCash = 40000m,
            FinalCash = 52600m,
            Difference = 0m
        });

        // Today open register
        var todayOpen = now.AddHours(-5);
        var regToday = new CashRegister
        {
            Id = target.GetNextCashRegisterId(),
            OpenDate = todayOpen,
            InitialAmount = 50000m,
            IsOpen = true
        };
        target.CashRegisters.Add(regToday);
        target.SetCurrentCashRegisterId(regToday.Id);

        // Today sales
        var saleToday1 = AddSeededSale(
            target,
            regToday.Id,
            now.AddHours(-4),
            cashier,
            [
                (prodLatte, 1, 4800m, "Tamaño: Grande (360 ml) · Leche: Entera", "Sin espuma extra"),
                (prodMedialunas, 1, null, null, null)
            ],
            [(PaymentMethod.Cash, 8700m, 10000m)],
            consumptions:
            [
                new SaleStockConsumption { IngredientId = ingCafe.Id, Quantity = 0.018m, Unit = ingCafe.Unit },
                new SaleStockConsumption { IngredientId = ingLecheEntera.Id, Quantity = 0.22m, Unit = ingLecheEntera.Unit }
            ]);

        var saleToday2 = AddSeededSale(
            target,
            regToday.Id,
            now.AddHours(-3),
            cashier,
            [
                (prodBurger, 2, 7000m, "Punto de cocción: A punto · Adicionales: Doble cheddar (+$1.100)", null),
                (prodAgua, 2, null, null, null)
            ],
            [(PaymentMethod.DebitCard, 18800m, null)],
            consumptions:
            [
                new SaleStockConsumption { IngredientId = ingPanBurger.Id, Quantity = 2m, Unit = ingPanBurger.Unit },
                new SaleStockConsumption { IngredientId = ingCarne.Id, Quantity = 2m, Unit = ingCarne.Unit },
                new SaleStockConsumption { IngredientId = ingCheddar.Id, Quantity = 0.08m, Unit = ingCheddar.Unit }
            ]);

        var saleToday3 = AddSeededSale(
            target,
            regToday.Id,
            now.AddHours(-2),
            owner,
            [(prodTostado, 2, null, null, null), (prodCapuccino, 2, null, null, null)],
            [(PaymentMethod.Cash, 10000m, 10000m), (PaymentMethod.MercadoPago, 12800m, null)],
            consumptions:
            [
                new SaleStockConsumption { IngredientId = ingCiabatta.Id, Quantity = 2m, Unit = ingCiabatta.Unit },
                new SaleStockConsumption { IngredientId = ingJamon.Id, Quantity = 0.18m, Unit = ingJamon.Unit },
                new SaleStockConsumption { IngredientId = ingQueso.Id, Quantity = 0.18m, Unit = ingQueso.Unit }
            ]);

        var saleToday4 = AddSeededSale(
            target,
            regToday.Id,
            now.AddMinutes(-75),
            owner,
            [(prodCroissant, 2, null, null, null), (prodEspresso, 2, null, null, null)],
            [(PaymentMethod.Transfer, 15480m, null)],
            discountType: DiscountType.Percentage,
            discountValue: 10m,
            authorizedBy: owner);

        var saleToday5 = AddSeededSale(
            target,
            regToday.Id,
            now.AddMinutes(-35),
            cashier,
            [(prodBudin, 2, null, null, null), (prodLimonada, 1, null, null, null)],
            [(PaymentMethod.Cash, 11500m, 15000m)]);

        // Manual cash withdrawal today
        target.CashMovements.Add(new CashMovement
        {
            Id = target.GetNextCashMovementId(),
            CashRegisterId = regToday.Id,
            Date = now.AddHours(-2).AddMinutes(15),
            Type = CashMovementType.Withdrawal,
            Amount = 4500m,
            UserId = owner.Id,
            Username = owner.Username,
            Reason = "Pago flete de reposición"
        });

        // Partial refund on saleToday5 (1 Budín refunded as Waste in Cash)
        var refund1 = new SaleRefund
        {
            Id = target.GetNextSaleRefundId(),
            SaleId = saleToday5.Id,
            Date = now.AddMinutes(-20),
            UserId = owner.Id,
            Username = owner.Username,
            Reason = "Cambio de pedido en mostrador",
            CashRegisterId = regToday.Id,
            Total = 3800m,
            Lines =
            [
                new SaleRefundLine
                {
                    SaleItemIndex = 0,
                    Quantity = 1,
                    Disposition = RefundDisposition.Waste,
                    Amount = 3800m
                }
            ],
            Payments =
            [
                new SaleRefundPayment { PaymentMethod = PaymentMethod.Cash, Amount = 3800m }
            ]
        };
        target.SaleRefunds.Add(refund1);
        target.CashMovements.Add(new CashMovement
        {
            Id = target.GetNextCashMovementId(),
            CashRegisterId = regToday.Id,
            Date = refund1.Date,
            Type = CashMovementType.Refund,
            Amount = refund1.Total,
            SaleId = saleToday5.Id,
            UserId = owner.Id,
            Username = owner.Username,
            Reason = "Devolución parcial demo"
        });

        // 10. Electronic fiscal documents (1 Authorized with CAE & QR + 1 Pending ready to retry)
        var vatLines1 = ArcaProtocol.BreakdownForSale(saleToday1, FiscalVoucherType.FacturaB);
        var cae1 = "79000000000001";
        target.FiscalDocuments.Add(new FiscalDocument
        {
            Id = target.GetNextFiscalDocumentId(),
            SaleId = saleToday1.Id,
            DocumentKind = FiscalDocumentKind.Invoice,
            VoucherType = FiscalVoucherType.FacturaB,
            PointOfSale = 1,
            VoucherNumber = 1,
            Status = FiscalDocumentStatus.Authorized,
            CustomerDocType = 99,
            CustomerDocNumber = "0",
            CustomerName = "Consumidor Final",
            NetAmount = vatLines1.Sum(v => v.Net),
            VatAmount = vatLines1.Sum(v => v.Vat),
            TotalAmount = saleToday1.Total,
            Cae = cae1,
            CaeExpiresAt = now.Date.AddDays(10),
            ArcaQrUrl = ArcaProtocol.BuildArcaQrUrl(DemoOptions.DemoCuit, 1, FiscalVoucherType.FacturaB, 1, saleToday1.Date, saleToday1.Total, 99, "0", cae1),
            AttemptsCount = 1,
            RequestedByUserId = cashier.Id,
            RequestedByUsername = cashier.Username,
            CreatedAtUtc = BusinessClock.ToUtc(saleToday1.Date),
            AuthorizedAtUtc = BusinessClock.ToUtc(saleToday1.Date),
            LastAttemptAtUtc = BusinessClock.ToUtc(saleToday1.Date)
        });

        var vatLines2 = ArcaProtocol.BreakdownForSale(saleToday2, FiscalVoucherType.FacturaB);
        target.FiscalDocuments.Add(new FiscalDocument
        {
            Id = target.GetNextFiscalDocumentId(),
            SaleId = saleToday2.Id,
            DocumentKind = FiscalDocumentKind.Invoice,
            VoucherType = FiscalVoucherType.FacturaB,
            PointOfSale = 1,
            Status = FiscalDocumentStatus.Pending,
            CustomerDocType = 99,
            CustomerDocNumber = "0",
            CustomerName = "Consumidor Final",
            NetAmount = vatLines2.Sum(v => v.Net),
            VatAmount = vatLines2.Sum(v => v.Vat),
            TotalAmount = saleToday2.Total,
            ErrorMessage = "En cola para emisión simulada ARCA",
            AttemptsCount = 0,
            RequestedByUserId = cashier.Id,
            RequestedByUsername = cashier.Username,
            CreatedAtUtc = BusinessClock.ToUtc(saleToday2.Date)
        });
    }

    private static decimal ingCafeCost(Invoice inv) =>
        inv.Items.First(i => i.IngredientName.StartsWith("Café", StringComparison.OrdinalIgnoreCase)).UnitPrice;

    private static ProductCategory AddCategory(DataStorageService target, string name)
    {
        var category = new ProductCategory { Id = target.GetNextProductCategoryId(), Name = name };
        target.ProductCategories.Add(category);
        return category;
    }

    private static Ingredient AddIngredient(DataStorageService target, string name, string unit, decimal currentStock, decimal minStock)
    {
        var ingredient = new Ingredient
        {
            Id = target.GetNextIngredientId(),
            Name = name,
            Unit = unit,
            IsActive = true,
            CurrentStock = currentStock,
            MinStock = minStock
        };
        target.Ingredients.Add(ingredient);
        return ingredient;
    }

    private static Supplier AddSupplier(DataStorageService target, string name, string cuit, TaxCondition condition)
    {
        var supplier = new Supplier
        {
            Id = target.GetNextSupplierId(),
            Name = name,
            Cuit = cuit,
            TaxCondition = condition
        };
        target.Suppliers.Add(supplier);
        return supplier;
    }

    private static InvoiceItem Line(Ingredient ing, decimal qty, decimal unitPrice, decimal? vatRate) => new()
    {
        IngredientId = ing.Id,
        IngredientName = ing.Name,
        Quantity = qty,
        Unit = ing.Unit,
        UnitPrice = unitPrice,
        VatRate = vatRate
    };

    private static Invoice AddInvoice(
        DataStorageService target,
        DateTime date,
        int supplierId,
        string number,
        InvoiceType type,
        string notes,
        List<InvoiceItem> items)
    {
        var id = target.GetNextInvoiceId();
        foreach (var item in items) item.InvoiceId = id;
        var invoice = new Invoice
        {
            Id = id,
            Date = date,
            SupplierId = supplierId,
            InvoiceNumber = number,
            Type = type,
            Notes = notes,
            Status = InvoiceStatus.Active,
            Items = items
        };
        target.Invoices.Add(invoice);
        return invoice;
    }

    private static void AddPurchaseMovements(DataStorageService target, Invoice invoice, DateTime date, User actor)
    {
        foreach (var item in invoice.Items)
        {
            var ing = target.Ingredients.First(i => i.Id == item.IngredientId);
            var resulting = ing.CurrentStock;
            var previous = Math.Max(0m, resulting - item.Quantity);
            target.StockMovements.Add(new StockMovement
            {
                Id = target.GetNextStockMovementId(),
                IngredientId = ing.Id,
                Date = date,
                Type = StockMovementType.InvoiceReceipt,
                Quantity = item.Quantity,
                Unit = ing.Unit,
                PreviousStock = previous,
                ResultingStock = resulting,
                Reason = $"Factura {invoice.InvoiceNumber}",
                InvoiceId = invoice.Id,
                UserId = actor.Id,
                Username = actor.Username
            });
        }
    }

    private static RecipeIngredient RecIng(Ingredient ing, decimal qty) => new()
    {
        IngredientId = ing.Id,
        IngredientName = ing.Name,
        Quantity = qty,
        Unit = ing.Unit
    };

    private static Product AddProduct(
        DataStorageService target,
        string name,
        decimal price,
        decimal? cost,
        int categoryId,
        int? recipeId,
        decimal vatRate,
        List<ProductOptionGroup>? optionGroups = null)
    {
        var product = new Product
        {
            Id = target.GetNextProductId(),
            Name = name,
            Price = price,
            Cost = cost,
            CategoryId = categoryId,
            RecipeId = recipeId,
            IsActive = true,
            VatRate = vatRate,
            OptionGroups = optionGroups ?? new List<ProductOptionGroup>()
        };
        target.Products.Add(product);
        return product;
    }

    private static void AddWasteMovement(
        DataStorageService target,
        Ingredient ing,
        decimal signedQty,
        DateTime date,
        User actor,
        string reason)
    {
        target.StockMovements.Add(new StockMovement
        {
            Id = target.GetNextStockMovementId(),
            IngredientId = ing.Id,
            Date = date,
            Type = StockMovementType.Waste,
            Quantity = signedQty,
            Unit = ing.Unit,
            PreviousStock = ing.CurrentStock - signedQty,
            ResultingStock = ing.CurrentStock,
            Reason = reason,
            WasteCategory = WasteCategory.RoturaODerrame,
            UserId = actor.Id,
            Username = actor.Username
        });
    }

    private static void AddCompletedStockCount(
        DataStorageService target,
        DateTime date,
        User actor,
        Ingredient ing,
        decimal expected,
        decimal counted,
        string reason)
    {
        var count = new StockCount
        {
            Date = date,
            UserId = actor.Id,
            Username = actor.Username,
            Notes = "Conteo rápido de cierre",
            AdjustedLineCount = expected == counted ? 0 : 1,
            Lines =
            [
                new StockCountLine
                {
                    IngredientId = ing.Id,
                    IngredientName = ing.Name,
                    Unit = ing.Unit,
                    ExpectedStock = expected,
                    CountedStock = counted,
                    Difference = counted - expected,
                    Reason = reason
                }
            ]
        };
        target.AddStockCount(count);
        target.StockMovements.Add(new StockMovement
        {
            Id = target.GetNextStockMovementId(),
            IngredientId = ing.Id,
            Date = date,
            Type = StockMovementType.CountAdjustment,
            Quantity = counted - expected,
            Unit = ing.Unit,
            PreviousStock = expected,
            ResultingStock = counted,
            Reason = reason,
            StockCountId = count.Id,
            UserId = actor.Id,
            Username = actor.Username
        });
    }

    private static Sale AddSeededSale(
        DataStorageService target,
        int cashRegisterId,
        DateTime date,
        User actor,
        IReadOnlyList<(Product Product, int Quantity, decimal? UnitPriceOverride, string? OptionsSummary, string? Notes)> items,
        IReadOnlyList<(PaymentMethod Method, decimal Amount, decimal? ReceivedAmount)> payments,
        IReadOnlyList<SaleStockConsumption>? consumptions = null,
        DiscountType discountType = DiscountType.None,
        decimal discountValue = 0m,
        User? authorizedBy = null)
    {
        var saleId = target.GetNextSaleId();
        var saleItems = items.Select((item, idx) => new SaleItem
        {
            SaleId = saleId,
            LineIndex = idx,
            ProductId = item.Product.Id,
            ProductName = item.Product.Name,
            Price = item.UnitPriceOverride ?? item.Product.Price,
            Quantity = item.Quantity,
            SelectedOptionsSummary = item.OptionsSummary,
            Notes = item.Notes,
            VatRate = item.Product.VatRate,
            StockConsumption = idx == 0 && consumptions != null
                ? consumptions.Select(c => new SaleStockConsumption { IngredientId = c.IngredientId, Quantity = c.Quantity, Unit = c.Unit }).ToList()
                : null
        }).ToList();

        var salePayments = payments.Select(p => new SalePayment
        {
            SaleId = saleId,
            PaymentMethod = p.Method,
            Amount = p.Amount,
            ReceivedAmount = p.ReceivedAmount
        }).ToList();

        var sale = new Sale
        {
            Id = saleId,
            CashRegisterId = cashRegisterId,
            Date = date,
            CreatedByUserId = actor.Id,
            CreatedByUsername = actor.Username,
            Status = SaleStatus.Completed,
            IsStockConsumptionReliable = consumptions != null,
            DiscountType = discountType,
            DiscountValue = discountValue,
            DiscountAuthorizedByUserId = authorizedBy?.Id,
            DiscountAuthorizedByUsername = authorizedBy?.Username,
            Items = saleItems,
            Payments = salePayments,
            StockConsumption = consumptions?.Select(c => new SaleStockConsumption
            {
                IngredientId = c.IngredientId,
                Quantity = c.Quantity,
                Unit = c.Unit
            }).ToList() ?? new List<SaleStockConsumption>()
        };

        target.Sales.Add(sale);

        foreach (var p in salePayments.Where(p => p.PaymentMethod == PaymentMethod.Cash && p.Amount > 0m))
        {
            target.CashMovements.Add(new CashMovement
            {
                Id = target.GetNextCashMovementId(),
                CashRegisterId = cashRegisterId,
                Date = date,
                Type = CashMovementType.Sale,
                Amount = p.Amount,
                SaleId = saleId,
                UserId = actor.Id,
                Username = actor.Username
            });
        }

        return sale;
    }
}
