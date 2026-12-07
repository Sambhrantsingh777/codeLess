using System;
using System.Diagnostics;
using System.IO;

namespace ReadmeScreenshots
{
    /// <summary>A small Python + TypeScript project in a temp folder, committed to git with one uncommitted change.</summary>
    internal static class DemoWorkspace
    {
        public static string Create()
        {
            string ws = Path.Combine(Path.GetTempPath(), "codeless-demo-" + Guid.NewGuid().ToString("N").Substring(0, 6), "shop-api");
            Directory.CreateDirectory(ws);
            Write(ws, "README.md", "# shop-api\n\nOrders, pricing and checkout for the demo shop.\n\n```bash\nuv run pytest\n```\n");
            Write(ws, "pyproject.toml", "[project]\nname = \"shop-api\"\nversion = \"0.4.0\"\nrequires-python = \">=3.11\"\ndependencies = [\"fastapi>=0.110\", \"pydantic>=2.6\"]\n");
            Write(ws, ".gitignore", ".venv/\n__pycache__/\nnode_modules/\ndist/\n");
            Write(ws, "app/__init__.py", "");
            Write(ws, "app/pricing.py", Pricing);
            Write(ws, "app/orders.py", OrdersOriginal);
            Write(ws, "app/models.py", Models);
            Write(ws, "app/api.py", Api);
            Write(ws, "tests/test_pricing.py", Tests);
            Write(ws, "web/package.json", "{\n  \"name\": \"shop-web\",\n  \"private\": true,\n  \"scripts\": { \"dev\": \"vite\", \"build\": \"tsc && vite build\" }\n}\n");
            Write(ws, "web/src/Cart.tsx", Cart);
            Write(ws, "web/src/api.ts", WebApi);
            Git(ws, "init", "-q", "-b", "main");
            Git(ws, "add", "-A");
            Git(ws, "-c", "user.name=Demo", "-c", "user.email=demo@example.com", "commit", "-q", "-m", "Initial commit");
            Write(ws, "app/orders.py", OrdersChanged);
            Write(ws, "app/refunds.py", Refunds);
            return ws;
        }

        private static void Write(string ws, string rel, string text)
        {
            string p = Path.Combine(ws, rel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(p));
            File.WriteAllText(p, text.Replace("\r\n", "\n"));
        }

        private static void Git(string ws, params string[] args)
        {
            var psi = new ProcessStartInfo("git") { WorkingDirectory = ws, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (string a in args) psi.ArgumentList.Add(a);
            using (var p = Process.Start(psi)) { p.WaitForExit(); }
        }

        public const string AgentReply =
@"I'll add the bulk discount after coupons so a coupon and the bulk rate stack the same way every time, and keep `apply_coupon` unchanged.

### File: app/pricing.py
<<<<<<< SEARCH
TAX_RATE = Decimal(""0.08"")
=======
TAX_RATE = Decimal(""0.08"")
BULK_MIN_ITEMS = 10
BULK_DISCOUNT = Decimal(""0.05"")
>>>>>>> REPLACE

### File: app/pricing.py
<<<<<<< SEARCH
    subtotal = sum(line.unit_price * line.quantity for line in order.lines)
    subtotal = apply_coupon(subtotal, order.coupon)
=======
    subtotal = sum(line.unit_price * line.quantity for line in order.lines)
    subtotal = apply_coupon(subtotal, order.coupon)
    if sum(line.quantity for line in order.lines) >= BULK_MIN_ITEMS:
        subtotal -= (subtotal * BULK_DISCOUNT).quantize(CENT)
>>>>>>> REPLACE

Review the diff in the editor, then Accept or Reject each hunk.";

        private const string Pricing =
@"from decimal import Decimal, ROUND_HALF_UP

from app.models import Coupon, Order

CENT = Decimal(""0.01"")
TAX_RATE = Decimal(""0.08"")


def apply_coupon(amount: Decimal, coupon: Coupon | None) -> Decimal:
    """"""Apply a percentage or fixed-amount coupon, never going below zero.""""""
    if coupon is None or not coupon.active:
        return amount
    if coupon.percent_off:
        amount -= (amount * coupon.percent_off / 100).quantize(CENT)
    if coupon.amount_off:
        amount -= coupon.amount_off
    return max(amount, Decimal(""0""))


def order_total(order: Order) -> Decimal:
    """"""Subtotal after coupons, plus tax, rounded to the cent.""""""
    subtotal = sum(line.unit_price * line.quantity for line in order.lines)
    subtotal = apply_coupon(subtotal, order.coupon)
    tax = (subtotal * TAX_RATE).quantize(CENT, rounding=ROUND_HALF_UP)
    return subtotal + tax


def format_price(amount: Decimal, currency: str = ""USD"") -> str:
    symbol = {""USD"": ""$"", ""EUR"": ""€"", ""GBP"": ""£""}.get(currency, currency + "" "")
    return f""{symbol}{amount:,.2f}""
";

        private const string Models =
@"from dataclasses import dataclass, field
from decimal import Decimal


@dataclass
class Coupon:
    code: str
    percent_off: int = 0
    amount_off: Decimal = Decimal(""0"")
    active: bool = True


@dataclass
class OrderLine:
    sku: str
    quantity: int
    unit_price: Decimal


@dataclass
class Order:
    order_id: str
    customer_id: str
    lines: list[OrderLine] = field(default_factory=list)
    coupon: Coupon | None = None
    status: str = ""open""
";

        private const string OrdersOriginal =
@"from app.models import Order
from app.pricing import order_total

_orders: dict[str, Order] = {}


def create_order(order: Order) -> Order:
    if order.order_id in _orders:
        raise ValueError(f""order {order.order_id} already exists"")
    _orders[order.order_id] = order
    return order


def get_order(order_id: str) -> Order:
    return _orders[order_id]


def close_order(order_id: str) -> str:
    order = get_order(order_id)
    order.status = ""closed""
    return str(order_total(order))
";

        private const string OrdersChanged =
@"import logging

from app.models import Order
from app.pricing import order_total

log = logging.getLogger(__name__)
_orders: dict[str, Order] = {}


def create_order(order: Order) -> Order:
    if order.order_id in _orders:
        raise ValueError(f""order {order.order_id} already exists"")
    _orders[order.order_id] = order
    log.info(""created order %s for %s"", order.order_id, order.customer_id)
    return order


def get_order(order_id: str) -> Order:
    try:
        return _orders[order_id]
    except KeyError:
        raise LookupError(f""unknown order {order_id}"") from None


def close_order(order_id: str) -> str:
    order = get_order(order_id)
    if order.status == ""closed"":
        return str(order_total(order))
    order.status = ""closed""
    return str(order_total(order))
";

        private const string Refunds =
@"from decimal import Decimal

from app.orders import get_order
from app.pricing import order_total


def refund(order_id: str, amount: Decimal | None = None) -> Decimal:
    order = get_order(order_id)
    total = order_total(order)
    return min(amount or total, total)
";

        private const string Api =
@"from fastapi import FastAPI, HTTPException

from app.orders import close_order, get_order

app = FastAPI(title=""shop-api"")


@app.get(""/orders/{order_id}"")
def read_order(order_id: str):
    try:
        return get_order(order_id)
    except LookupError:
        raise HTTPException(status_code=404, detail=f""order {order_id} not found"")


@app.post(""/orders/{order_id}/close"")
def close(order_id: str):
    return {""order_id"": order_id, ""total"": close_order(order_id)}
";

        private const string Tests =
@"from decimal import Decimal

from app.models import Coupon, Order, OrderLine
from app.pricing import apply_coupon, order_total


def test_coupon_never_negative():
    assert apply_coupon(Decimal(""5""), Coupon(""BIG"", amount_off=Decimal(""20""))) == 0


def test_total_includes_tax():
    order = Order(order_id=""o-1"", customer_id=""c-1"", lines=[OrderLine(""sku-1"", 2, Decimal(""10.00""))])
    assert order_total(order) == Decimal(""21.60"")
";

        private const string Cart =
@"import { useMemo } from ""react"";
import { closeOrder, type Order } from ""./api"";

type Props = { order: Order; onClosed: (total: string) => void };

export function Cart({ order, onClosed }: Props) {
  const items = useMemo(
    () => order.lines.reduce((n, line) => n + line.quantity, 0),
    [order.lines],
  );

  async function checkout() {
    const { total } = await closeOrder(order.order_id);
    onClosed(total);
  }

  return (
    <section className=""cart"">
      <h2>Your cart ({items} items)</h2>
      <ul>
        {order.lines.map((line) => (
          <li key={line.sku}>
            {line.sku} × {line.quantity}
          </li>
        ))}
      </ul>
      <button onClick={checkout}>Checkout</button>
    </section>
  );
}
";

        private const string WebApi =
@"export type OrderLine = { sku: string; quantity: number; unit_price: string };
export type Order = { order_id: string; customer_id: string; lines: OrderLine[] };

export async function closeOrder(orderId: string): Promise<{ order_id: string; total: string }> {
  const res = await fetch(`/orders/${orderId}/close`, { method: ""POST"" });
  if (!res.ok) throw new Error(`close failed: ${res.status}`);
  return res.json();
}
";
    }
}
