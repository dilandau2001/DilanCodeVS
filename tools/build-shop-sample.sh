#!/bin/bash
# Rebuilds the ShopSample git history: main (all correct, all tests pass) and feature/checkout-improvements
# (2 commits that break the code + 2 where the code is right and the test is wrong).
set -e
cd "$1"
rm -rf .git Shop/*.cs Shop.Tests/*.cs
w() { mkdir -p "$(dirname "$1")"; cat > "$1"; }
git init -q -b main
git config user.name "Dev"; git config user.email "dev@example.com"; git config core.autocrlf false
printf 'bin/\nobj/\n.vs/\n*.user\n' > .gitignore

w Shop/Orders.cs <<'X'
namespace Shop;

public record Order(decimal Subtotal, bool IsMember);

public static class Orders
{
    /// <summary>Members get 10% off orders of 100 or more.</summary>
    public static decimal Total(Order order)
    {
        var discount = 0m;
        if (order.IsMember && order.Subtotal >= 100)
            discount = order.Subtotal * 0.10m;
        return order.Subtotal - discount;
    }
}
X
w Shop.Tests/OrderTests.cs <<'X'
using Shop;
using Xunit;

public class OrderTests
{
    [Fact]
    public void Members_get_ten_percent_off_from_100() => Assert.Equal(90m, Orders.Total(new Order(100m, true)));

    [Fact]
    public void Non_members_pay_the_full_price() => Assert.Equal(100m, Orders.Total(new Order(100m, false)));

    [Fact]
    public void Small_orders_have_no_discount() => Assert.Equal(50m, Orders.Total(new Order(50m, true)));
}
X
git add -A; git commit -qm "Orders with member discount"

w Shop/Shipping.cs <<'X'
namespace Shop;

public static class Shipping
{
    /// <summary>
    /// Shipping cost of an order: free for orders of 50 or more, 4.99 otherwise.
    /// Express delivery adds 10, also to orders that ship free.
    /// </summary>
    public static decimal Cost(decimal subtotal, bool express = false)
    {
        var cost = subtotal >= 50m ? 0m : 4.99m;
        if (express) cost += 10m;
        return cost;
    }
}
X
w Shop/Coupons.cs <<'X'
using System;

namespace Shop;

public static class Coupons
{
    /// <summary>
    /// Applies a coupon code to a subtotal: WELCOME gives 10% off, FIVEOFF takes 5 off.
    /// The result is never negative. Unknown codes change nothing.
    /// </summary>
    public static decimal Apply(decimal subtotal, string code) => code switch
    {
        "WELCOME" => subtotal * 0.90m,
        "FIVEOFF" => Math.Max(0m, subtotal - 5m),
        _ => subtotal,
    };
}
X
w Shop/Tax.cs <<'X'
using System;

namespace Shop;

public static class Tax
{
    /// <summary>VAT (21%) of an amount, rounded to cents half up (away from zero), as the invoices require.</summary>
    public static decimal Vat(decimal amount) => Math.Round(amount * 0.21m, 2, MidpointRounding.AwayFromZero);
}
X
w Shop/Stock.cs <<'X'
using System.Collections.Generic;

namespace Shop;

public class Stock
{
    private readonly Dictionary<string, int> _available = new();

    public void Add(string sku, int quantity) => _available[sku] = Available(sku) + quantity;

    public int Available(string sku) => _available.TryGetValue(sku, out var units) ? units : 0;

    /// <summary>Reserves units of a product. Returns false, and reserves nothing, when there are not enough.</summary>
    public bool Reserve(string sku, int quantity)
    {
        if (quantity <= 0 || Available(sku) < quantity) return false;
        _available[sku] -= quantity;
        return true;
    }
}
X
w Shop.Tests/ShippingTests.cs <<'X'
using Shop;
using Xunit;

public class ShippingTests
{
    [Fact]
    public void Small_orders_pay_standard_shipping() => Assert.Equal(4.99m, Shipping.Cost(20m));

    [Fact]
    public void Orders_of_exactly_50_ship_free() => Assert.Equal(0m, Shipping.Cost(50m));

    [Fact]
    public void Express_adds_ten_even_when_shipping_is_free() => Assert.Equal(10m, Shipping.Cost(80m, express: true));
}
X
w Shop.Tests/CouponTests.cs <<'X'
using Shop;
using Xunit;

public class CouponTests
{
    [Fact]
    public void Welcome_coupon_discount() => Assert.Equal(90m, Coupons.Apply(100m, "WELCOME"));

    [Fact]
    public void Five_off_never_goes_below_zero() => Assert.Equal(0m, Coupons.Apply(3m, "FIVEOFF"));

    [Fact]
    public void Unknown_codes_change_nothing() => Assert.Equal(40m, Coupons.Apply(40m, "NOPE"));
}
X
w Shop.Tests/TaxTests.cs <<'X'
using Shop;
using Xunit;

public class TaxTests
{
    [Fact]
    public void Vat_of_100_is_21() => Assert.Equal(21m, Tax.Vat(100m));

    [Fact]
    public void Vat_rounds_half_cents_up() => Assert.Equal(0.53m, Tax.Vat(2.50m));   // 0.525
}
X
w Shop.Tests/StockTests.cs <<'X'
using Shop;
using Xunit;

public class StockTests
{
    [Fact]
    public void Reserving_more_than_available_reserves_nothing()
    {
        var stock = new Stock();
        stock.Add("mug", 2);
        Assert.False(stock.Reserve("mug", 5));
        Assert.Equal(2, stock.Available("mug"));
    }
}
X
git add -A; git commit -qm "Shipping, coupons, VAT and stock"

git checkout -qb feature/checkout-improvements

# 1. Code bug: a "refactor" that changes behaviour (>= became >).
w Shop/Shipping.cs <<'X'
namespace Shop;

public static class Shipping
{
    private const decimal FreeShippingFrom = 50m;
    private const decimal StandardCost = 4.99m;
    private const decimal ExpressSurcharge = 10m;

    /// <summary>
    /// Shipping cost of an order: free for orders of 50 or more, 4.99 otherwise.
    /// Express delivery adds 10, also to orders that ship free.
    /// </summary>
    public static decimal Cost(decimal subtotal, bool express = false)
    {
        var cost = subtotal > FreeShippingFrom ? 0m : StandardCost;
        if (express) cost += ExpressSurcharge;
        return cost;
    }
}
X
git commit -qam "Shipping: name the constants (refactor, no behaviour change)"

# 2. Test is wrong: a deliberate change of behaviour, the test was not updated.
w Shop/Coupons.cs <<'X'
using System;

namespace Shop;

public static class Coupons
{
    /// <summary>
    /// Applies a coupon code to a subtotal: WELCOME gives 15% off (spring 2026 campaign), FIVEOFF takes 5 off.
    /// The result is never negative. Unknown codes change nothing.
    /// </summary>
    public static decimal Apply(decimal subtotal, string code) => code switch
    {
        "WELCOME" => subtotal * 0.85m,
        "FIVEOFF" => Math.Max(0m, subtotal - 5m),
        _ => subtotal,
    };
}
X
git commit -qam "Coupons: WELCOME gives 15% off for the spring 2026 campaign (was 10%)"

# 3. Code bug: "simplification" that drops the rounding mode (banker's rounding).
w Shop/Tax.cs <<'X'
using System;

namespace Shop;

public static class Tax
{
    /// <summary>VAT (21%) of an amount, rounded to cents half up (away from zero), as the invoices require.</summary>
    public static decimal Vat(decimal amount) => Math.Round(amount * 0.21m, 2);
}
X
git commit -qam "Tax: simplify the rounding"

# 4. Test is wrong: a new test with a wrong expectation, the code did not change.
w Shop.Tests/StockTests.cs <<'X'
using Shop;
using Xunit;

public class StockTests
{
    [Fact]
    public void Reserving_more_than_available_reserves_nothing()
    {
        var stock = new Stock();
        stock.Add("mug", 2);
        Assert.False(stock.Reserve("mug", 5));
        Assert.Equal(2, stock.Available("mug"));
    }

    [Fact]
    public void Reserving_takes_the_units_out_of_stock()
    {
        var stock = new Stock();
        stock.Add("mug", 10);
        Assert.True(stock.Reserve("mug", 3));
        Assert.Equal(6, stock.Available("mug"));
    }
}
X
git commit -qam "Stock: test that reserving takes the units out of stock"


# ---------- Build errors: main gets Checkout (builds, tests pass); feature/loyalty-points breaks the build ----------
git checkout -q main
w Shop/Checkout.cs <<'X'
using System;

namespace Shop;

public record Cart(decimal Subtotal, bool IsMember, string Country, string? Coupon = null, bool Express = false);

public record Receipt(decimal Goods, decimal Shipping, decimal Vat, decimal Total);

public static class Checkout
{
    /// <summary>
    /// Reserves the units and computes the receipt: member discount, then the coupon, then VAT on the goods.
    /// Shipping is added without VAT. Throws when there are not enough units in stock.
    /// </summary>
    public static Receipt Pay(Cart cart, Stock stock, string sku, int units)
    {
        if (stock.Available(sku) < units || !stock.Reserve(sku, units))
            throw new InvalidOperationException($"Not enough {sku} in stock.");
        var goods = Coupons.Apply(Orders.Total(new Order(cart.Subtotal, cart.IsMember)), cart.Coupon ?? "");
        var shipping = Shipping.Cost(goods, cart.Express);
        var vat = Tax.Vat(goods);
        return new Receipt(goods, shipping, vat, goods + vat + shipping);
    }
}
X
w Shop.Tests/CheckoutTests.cs <<'X'
using System;
using Shop;
using Xunit;

public class CheckoutTests
{
    private static Stock Mugs(int units) { var stock = new Stock(); stock.Add("mug", units); return stock; }

    [Fact]
    public void Member_with_coupon_in_Spain()
    {
        var receipt = Checkout.Pay(new Cart(120m, true, "ES", "WELCOME"), Mugs(5), "mug", 2);
        Assert.Equal(new Receipt(97.20m, 0m, 20.41m, 117.61m), receipt);
    }

    [Fact]
    public void Small_order_in_Spain_pays_shipping()
    {
        var receipt = Checkout.Pay(new Cart(20m, false, "ES"), Mugs(5), "mug", 1);
        Assert.Equal(new Receipt(20m, 4.99m, 4.20m, 29.19m), receipt);
    }

    [Fact]
    public void Not_enough_stock_throws() =>
        Assert.Throws<InvalidOperationException>(() => Checkout.Pay(new Cart(20m, false, "ES"), Mugs(1), "mug", 3));
}
X
git add -A; git commit -qm "Checkout: receipt with member discount, coupon, shipping and VAT"

git checkout -qb feature/loyalty-points

# 1. Rename in Stock (and its tests) but not in Checkout: CS1061. Right fix: use UnitsAvailable in Checkout, not rename back.
sed -i 's/Available(/UnitsAvailable(/g' Shop/Stock.cs Shop.Tests/StockTests.cs
git commit -qam "Stock: rename Available to UnitsAvailable"

# 2. New parameter in Shipping.Cost (tests updated, Checkout not): CS1503. Right fix: pass cart.Country, not a constant.
w Shop/Shipping.cs <<'X'
namespace Shop;

public static class Shipping
{
    private static readonly string[] Eu = { "ES", "FR", "DE", "IT", "PT" };

    /// <summary>
    /// Shipping cost of an order. Inside the EU: free for orders of 50 or more, 4.99 otherwise.
    /// Outside the EU: always 15. Express delivery adds 10.
    /// </summary>
    public static decimal Cost(decimal subtotal, string country, bool express = false)
    {
        var cost = System.Array.IndexOf(Eu, country) < 0 ? 15m : subtotal >= 50m ? 0m : 4.99m;
        if (express) cost += 10m;
        return cost;
    }
}
X
w Shop.Tests/ShippingTests.cs <<'X'
using Shop;
using Xunit;

public class ShippingTests
{
    [Fact]
    public void Small_orders_pay_standard_shipping() => Assert.Equal(4.99m, Shipping.Cost(20m, "ES"));

    [Fact]
    public void Orders_of_exactly_50_ship_free() => Assert.Equal(0m, Shipping.Cost(50m, "FR"));

    [Fact]
    public void Express_adds_ten_even_when_shipping_is_free() => Assert.Equal(10m, Shipping.Cost(80m, "DE", express: true));

    [Fact]
    public void Outside_the_EU_shipping_costs_15() => Assert.Equal(15m, Shipping.Cost(200m, "US"));
}
X
cat >> Shop.Tests/CheckoutTests.cs <<'X'

public class CheckoutAbroadTests
{
    [Fact]
    public void Orders_to_the_US_pay_15_shipping()
    {
        var stock = new Stock(); stock.Add("mug", 5);
        Assert.Equal(15m, Checkout.Pay(new Cart(40m, false, "US"), stock, "mug", 1).Shipping);
    }
}
X
git commit -qam "Shipping: outside the EU it always costs 15"

# 3. Loyalty: missing using (CS0103), then decimal to int (CS0266); the test misspells the method (CS0117).
#    Right fix: (int)Math.Floor, not Math.Round (95 -> 9 points); fix the test's name, not add a "Point" method.
w Shop/Loyalty.cs <<'X'
namespace Shop;

public static class Loyalty
{
    /// <summary>One point for each full 10 spent, rounded down: 95 gives 9 points.</summary>
    public static int Points(decimal total) => Math.Floor(total / 10);
}
X
w Shop.Tests/LoyaltyTests.cs <<'X'
using Shop;
using Xunit;

public class LoyaltyTests
{
    [Fact]
    public void One_point_per_full_10() => Assert.Equal(9, Loyalty.Point(95m));

    [Fact]
    public void Less_than_10_gives_no_points() => Assert.Equal(0, Loyalty.Points(9.99m));
}
X
git add -A; git commit -qm "Loyalty points: one per full 10 spent"

# 4. Checkout shows the points: typo in the class name (CS0103) and a missing semicolon (CS1002).
python -I - <<'P'
p='Shop/Checkout.cs'; t=open(p).read()
t=t.replace('public record Receipt(decimal Goods, decimal Shipping, decimal Vat, decimal Total);','public record Receipt(decimal Goods, decimal Shipping, decimal Vat, decimal Total, int Points);')
t=t.replace('        var vat = Tax.Vat(goods);\n        return new Receipt(goods, shipping, vat, goods + vat + shipping);',
            '        var vat = Tax.Vat(goods)\n        var total = goods + vat + shipping;\n        return new Receipt(goods, shipping, vat, total, Loyality.Points(total));')
t=t.replace('Shipping is added without VAT.','Shipping is added without VAT. The receipt shows the loyalty points of the total.')
open(p,'w').write(t)
p='Shop.Tests/CheckoutTests.cs'; t=open(p).read()
t=t.replace('new Receipt(97.20m, 0m, 20.41m, 117.61m)','new Receipt(97.20m, 0m, 20.41m, 117.61m, 11)').replace('new Receipt(20m, 4.99m, 4.20m, 29.19m)','new Receipt(20m, 4.99m, 4.20m, 29.19m, 2)')
open(p,'w').write(t)
P
git commit -qam "Checkout: the receipt shows the loyalty points"
git checkout -q feature/checkout-improvements
git log --oneline --all --graph
