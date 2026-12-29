namespace GastroApp.Models;

public enum CashMovementType
{
    Sale = 0,
    Income = 1,
    Expense = 2,
    Withdrawal = 3,
    // Automatic outflow created by a sale refund, linked to the sale; never entered manually.
    Refund = 4,
    // Automatic outflow created by voiding a sale collected in cash, linked to the sale; never entered manually.
    SaleCancellation = 5,
    // Automatic inflow of a payment on an open account, linked to its sale once the rest is charged.
    AccountPayment = 6,
    // Automatic outflow created by voiding a payment on an open account.
    AccountPaymentVoid = 7
}
