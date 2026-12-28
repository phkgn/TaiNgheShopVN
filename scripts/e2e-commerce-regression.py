import json
import os
import sqlite3
import sys
import traceback
import uuid
from pathlib import Path

import requests
from bs4 import BeautifulSoup

BASE = "http://localhost:5037"
# Canonical dev SQLite DB (relative connection string resolves against TaiNgheVN.Web, not CWD).
DB = Path(os.environ.get("TAINGHEVN_DB") or (Path(__file__).resolve().parents[1] / "TaiNgheVN.Web" / "TaiNgheVN.db"))

SHIPPING_PROVINCE = "Thành phố Hồ Chí Minh"
SHIPPING_DISTRICT = "Quận Tân Phú"
SHIPPING_ADDRESS = "123 Duong Test, Quận Tân Phú, Thành phố Hồ Chí Minh"


class RegressionFailure(AssertionError):
    pass


def fail(message):
    raise RegressionFailure(message)


def require(condition, message):
    if not condition:
        fail(message)


def assert_status(response, expected, step):
    allowed = expected if isinstance(expected, (tuple, list, set)) else (expected,)
    if response.status_code not in allowed:
        body = response.text[:500] if hasattr(response, "text") else ""
        fail(f"{step}: expected HTTP {sorted(allowed)}, got {response.status_code}; body={body!r}")


def json_payload(response, step):
    try:
        return response.json()
    except ValueError:
        fail(f"{step}: response is not valid JSON (HTTP {response.status_code}); body={response.text[:500]!r}")


def assert_json_success(response, step, expected_status=200, expected_success=True):
    assert_status(response, expected_status, step)
    data = json_payload(response, step)
    require(isinstance(data, dict), f"{step}: expected JSON object, got {type(data).__name__}")
    require(
        data.get("success") is expected_success,
        f"{step}: expected success={expected_success}, got {data!r}",
    )
    return data


def extract_token(response, step):
    soup = BeautifulSoup(response.text, "html.parser")
    el = soup.select_one('input[name="__RequestVerificationToken"]')
    require(el is not None and bool(el.get("value")), f"{step}: missing anti-forgery token")
    return el.get("value")


def token(session, path):
    response = session.get(BASE + path, timeout=20)
    assert_status(response, 200, f"GET {path}")
    return extract_token(response, f"GET {path}")


def login(email, password):
    s = requests.Session()
    response = s.get(BASE + "/Account/Login", timeout=20)
    assert_status(response, 200, "GET /Account/Login")
    t = extract_token(response, "GET /Account/Login")
    response = s.post(
        BASE + "/Account/Login",
        data={"Email": email, "Password": password, "RememberMe": "false", "__RequestVerificationToken": t},
        allow_redirects=False,
        timeout=20,
    )
    assert_status(response, (302, 303), f"POST /Account/Login ({email})")
    location = response.headers.get("Location", "")
    require(
        "/Account/Login" not in location and "TwoFactor" not in location,
        f"login failed for {email}: redirect Location={location!r}",
    )
    return s


def db():
    require(DB.exists(), f"SQLite DB not found at {DB}")
    connection = sqlite3.connect(DB, timeout=10)
    connection.row_factory = sqlite3.Row
    return connection


def discover_fixture(session):
    products = []
    page = 1
    while True:
        response = session.get(BASE + f"/api/products?page={page}&pageSize=50", timeout=20)
        assert_status(response, 200, f"GET /api/products?page={page}")
        data = json_payload(response, f"GET /api/products?page={page}")
        require(isinstance(data, dict), f"GET /api/products?page={page}: expected JSON object")
        items = data.get("items")
        require(isinstance(items, list), f"GET /api/products?page={page}: missing items list")
        products.extend(items)
        if not data.get("hasNext"):
            break
        page += 1
        require(page <= 200, "GET /api/products: pagination did not terminate")

    require(products, "GET /api/products: no active products found")

    candidates = [
        item
        for item in products
        if isinstance(item, dict)
        and isinstance(item.get("id"), int)
        and item["id"] > 0
        and isinstance(item.get("stock"), int)
        and item["stock"] > 0
    ]
    require(candidates, "GET /api/products: no active in-stock products found")

    def candidate_price(item):
        display_price = item.get("displayPrice")
        return (display_price if isinstance(display_price, int) else 10**18, item["id"])

    candidates.sort(key=candidate_price)

    connection = db()
    try:
        for item in candidates:
            product_id = item["id"]
            response = session.get(BASE + f"/api/products/{product_id}", timeout=20)
            assert_status(response, 200, f"GET /api/products/{product_id}")
            details = json_payload(response, f"GET /api/products/{product_id}")
            require(isinstance(details, dict), f"GET /api/products/{product_id}: expected JSON object")

            variants = details.get("variants") or []
            require(isinstance(variants, list), f"GET /api/products/{product_id}: variants is not a list")

            valid_variants = []
            for variant in variants:
                if not isinstance(variant, dict):
                    continue
                variant_id = variant.get("id")
                stock = variant.get("stock")
                unit_price = variant.get("effectivePrice")
                if not isinstance(variant_id, int) or variant_id <= 0:
                    continue
                if not isinstance(stock, int) or stock <= 0:
                    continue
                if not isinstance(unit_price, int) or unit_price <= 0:
                    continue

                row = connection.execute(
                    "SELECT v.Stock AS variant_stock, v.IsActive AS variant_active, "
                    "p.IsActive AS product_active "
                    "FROM ProductVariants v JOIN Products p ON p.Id = v.ProductId "
                    "WHERE v.Id = ? AND v.ProductId = ?",
                    (variant_id, product_id),
                ).fetchone()
                if row is None:
                    continue
                if row["variant_active"] != 1 or row["product_active"] != 1:
                    continue
                if int(row["variant_stock"]) <= 0:
                    continue

                valid_variants.append(
                    {
                        "product_id": product_id,
                        "product_name": details.get("name") or item.get("name"),
                        "variant_id": variant_id,
                        "variant_stock": int(row["variant_stock"]),
                        "unit_price": unit_price,
                    }
                )

            if valid_variants:
                valid_variants.sort(key=lambda entry: (entry["unit_price"], entry["variant_id"]))
                return valid_variants[0]

        fail("no active product with an in-stock active variant could be discovered")
    finally:
        connection.close()


def next_missing_variant_id():
    connection = db()
    try:
        row = connection.execute("SELECT COALESCE(MAX(Id), 0) + 1 FROM ProductVariants").fetchone()
        return int(row[0])
    finally:
        connection.close()


def get_stock(product_id, variant_id):
    connection = db()
    try:
        if variant_id > 0:
            row = connection.execute(
                "SELECT Stock FROM ProductVariants WHERE Id = ? AND ProductId = ?",
                (variant_id, product_id),
            ).fetchone()
        else:
            row = connection.execute("SELECT Stock FROM Products WHERE Id = ?", (product_id,)).fetchone()
        require(row is not None, f"stock row missing for product={product_id}, variant={variant_id}")
        return int(row["Stock"])
    finally:
        connection.close()


def get_order(order_id):
    connection = db()
    try:
        row = connection.execute(
            "SELECT Id, Status, Total, DiscountedTotal, ShippingProvince, ShippingDistrict, ShippingFee "
            "FROM Orders WHERE Id = ?",
            (order_id,),
        ).fetchone()
        return dict(row) if row else None
    finally:
        connection.close()


def get_cancel_stock_log(order_id, product_id, variant_id):
    connection = db()
    try:
        row = connection.execute(
            "SELECT Id, ChangeQty, OldStock, NewStock, Type FROM StockLogs "
            "WHERE Type = 'CancelReturn' AND ReferenceId = ? AND ProductId = ? AND VariantId = ? "
            "ORDER BY Id DESC LIMIT 1",
            (f"Order#{order_id}", product_id, variant_id),
        ).fetchone()
        return dict(row) if row else None
    finally:
        connection.close()


def clear_cart(session):
    t = token(session, "/Cart")
    response = session.post(
        BASE + "/Cart/ClearJson",
        headers={"RequestVerificationToken": t},
        data={},
        timeout=20,
    )
    return assert_json_success(response, "POST /Cart/ClearJson")


def add_to_cart(session, product_id, variant_id, expected_success, step):
    t = token(session, f"/Products/Details/{product_id}")
    response = session.post(
        BASE + "/Cart/AddJson",
        headers={"RequestVerificationToken": t},
        data={"productId": product_id, "variantId": variant_id, "quantity": 1},
        timeout=20,
    )
    return assert_json_success(response, step, expected_success=expected_success)


def find_review_product(email):
    connection = db()
    try:
        row = connection.execute(
            """
            SELECT oi.ProductId AS product_id, p.Name AS product_name
            FROM OrderItems oi
            JOIN Orders o ON o.Id = oi.OrderId
            JOIN AspNetUsers u ON u.Id = o.UserId
            JOIN Products p ON p.Id = oi.ProductId
            WHERE u.Email = ?
              AND p.IsActive = 1
              AND o.Status NOT IN ('Pending', 'Cancelled')
              AND NOT EXISTS (
                  SELECT 1 FROM Reviews r WHERE r.UserId = u.Id AND r.ProductId = oi.ProductId
              )
            ORDER BY o.OrderDate DESC, oi.Id DESC
            LIMIT 1
            """,
            (email,),
        ).fetchone()
        return dict(row) if row else None
    finally:
        connection.close()


def review_exists_with_comment(product_id, email, comment):
    connection = db()
    try:
        row = connection.execute(
            "SELECT COUNT(*) AS total FROM Reviews "
            "WHERE ProductId = ? AND UserId = (SELECT Id FROM AspNetUsers WHERE Email = ?) AND Comment = ?",
            (product_id, email, comment),
        ).fetchone()
        return int(row["total"]) > 0
    finally:
        connection.close()


def get_latest_review(product_id, email):
    connection = db()
    try:
        row = connection.execute(
            "SELECT Id, Rating, IsApproved FROM Reviews "
            "WHERE ProductId = ? AND UserId = (SELECT Id FROM AspNetUsers WHERE Email = ?) "
            "ORDER BY Id DESC LIMIT 1",
            (product_id, email),
        ).fetchone()
        return dict(row) if row else None
    finally:
        connection.close()


def run():
    result = {}
    customer_email = "khach@tainghe.vn"
    session = login(customer_email, "User@123")

    result["clear_before"] = clear_cart(session)

    fixture = discover_fixture(session)
    product_id = fixture["product_id"]
    variant_id = fixture["variant_id"]
    result["fixture"] = {
        "product_id": product_id,
        "product_name": fixture["product_name"],
        "variant_id": variant_id,
        "unit_price": fixture["unit_price"],
    }

    # C04/B5: variant guard + unknown variant guard.
    result["variant_guard"] = add_to_cart(
        session,
        product_id,
        0,
        expected_success=False,
        step="POST /Cart/AddJson (missing variant guard)",
    )

    invalid_variant_id = next_missing_variant_id()
    result["variant_add"] = add_to_cart(
        session,
        product_id,
        invalid_variant_id,
        expected_success=False,
        step="POST /Cart/AddJson (unknown variant)",
    )

    result["clear_after_invalid"] = clear_cart(session)

    result["cheap_add"] = add_to_cart(
        session,
        product_id,
        variant_id,
        expected_success=True,
        step="POST /Cart/AddJson (valid variant)",
    )
    cart_items = result["cheap_add"].get("cart", {}).get("items")
    require(
        isinstance(cart_items, list)
        and any(
            isinstance(item, dict)
            and item.get("productId") == product_id
            and item.get("variantId") == variant_id
            for item in cart_items
        ),
        "POST /Cart/AddJson (valid variant): added line not present in cart response",
    )

    # Checkout page: server-rendered total should not include shipping.
    checkout = session.get(BASE + "/Checkout", timeout=20)
    assert_status(checkout, 200, "GET /Checkout")
    checkout_token = extract_token(checkout, "GET /Checkout")
    soup = BeautifulSoup(checkout.text, "html.parser")
    grand = soup.select_one("#grandTotalEl")
    require(grand is not None, "GET /Checkout: missing #grandTotalEl")
    result["checkout_total"] = grand.get_text(strip=True)
    result["checkout_ship_note"] = "thanh toán khi nhận hàng" in checkout.text.lower()
    require(result["checkout_ship_note"], "GET /Checkout: COD payment option missing")

    stock_before_order = get_stock(product_id, variant_id)
    require(stock_before_order >= 1, f"variant stock must be >= 1, got {stock_before_order}")
    result["stock_before_order"] = stock_before_order

    # Place a COD order as JSON.
    response = session.post(
        BASE + "/Checkout/PlaceOrderJson",
        headers={"RequestVerificationToken": checkout_token, "X-Idempotency-Key": str(uuid.uuid4())},
        json={
            "ShippingName": "QA Regression",
            "ShippingProvince": SHIPPING_PROVINCE,
            "ShippingDistrict": SHIPPING_DISTRICT,
            "ShippingAddress": SHIPPING_ADDRESS,
            "ShippingPhone": "0901234567",
            "PaymentMethod": "COD",
        },
        timeout=30,
    )
    order_json = assert_json_success(response, "POST /Checkout/PlaceOrderJson")
    result["place_order"] = order_json
    order_id = order_json.get("orderId")
    require(
        isinstance(order_id, int) and order_id > 0,
        f"POST /Checkout/PlaceOrderJson: missing/invalid orderId in {order_json!r}",
    )

    order_db = get_order(order_id)
    require(order_db is not None, f"order #{order_id} not found in DB after PlaceOrderJson")
    result["order_db"] = order_db
    require(order_db.get("Status") == "Pending", f"order #{order_id}: expected Pending, got {order_db!r}")
    require(
        order_db.get("ShippingProvince") == SHIPPING_PROVINCE,
        f"order #{order_id}: ShippingProvince mismatch: {order_db!r}",
    )
    require(
        order_db.get("ShippingDistrict") == SHIPPING_DISTRICT,
        f"order #{order_id}: ShippingDistrict mismatch: {order_db!r}",
    )

    stock_after_order = get_stock(product_id, variant_id)
    result["stock_after_order"] = stock_after_order
    require(
        stock_after_order == stock_before_order - 1,
        f"stock not deducted after order: before={stock_before_order}, after={stock_after_order}",
    )

    detail = session.get(BASE + f"/Account/OrderDetails/{order_id}", timeout=20)
    assert_status(detail, 200, "GET /Account/OrderDetails")
    result["order_detail_pending"] = "Chờ xử lý" in detail.text
    result["cancel_button"] = "Hủy đơn" in detail.text
    require(result["order_detail_pending"], "GET /Account/OrderDetails: Pending status missing")
    require(result["cancel_button"], "GET /Account/OrderDetails: cancel button missing")
    detail_token = extract_token(detail, "GET /Account/OrderDetails")

    response = session.post(
        BASE + f"/Account/CancelOrder/{order_id}",
        data={"id": order_id, "__RequestVerificationToken": detail_token},
        allow_redirects=False,
        timeout=20,
    )
    assert_status(response, (302, 303), "POST /Account/CancelOrder")
    location = response.headers.get("Location", "")
    require("/Account/MyOrders" in location, f"POST /Account/CancelOrder: unexpected redirect Location={location!r}")

    order_after_cancel = get_order(order_id)
    require(order_after_cancel is not None, f"order #{order_id} missing after CancelOrder")
    result["order_after_cancel"] = order_after_cancel
    require(
        order_after_cancel.get("Status") == "Cancelled",
        f"order #{order_id}: expected Cancelled, got {order_after_cancel!r}",
    )

    stock_after_cancel = get_stock(product_id, variant_id)
    result["stock_after_cancel"] = stock_after_cancel
    require(
        stock_after_cancel == stock_before_order,
        f"stock not restored after cancel: before={stock_before_order}, after_cancel={stock_after_cancel}",
    )

    restore_log = get_cancel_stock_log(order_id, product_id, variant_id)
    result["stock_restore_log"] = restore_log
    require(restore_log is not None, f"missing CancelReturn StockLog for order #{order_id}")
    require(
        restore_log.get("ChangeQty") == 1,
        f"CancelReturn StockLog expected ChangeQty=1, got {restore_log!r}",
    )

    # C16/B6: review pending + rating validation (dynamic product that customer purchased).
    review_product = find_review_product(customer_email)
    if review_product is None:
        result["review_created"] = None
        result["rating_out_of_range_rejected"] = None
        result["review_skipped"] = "no unreviewed purchased product for customer"
    else:
        review_product_id = review_product["product_id"]
        review_page = session.get(BASE + f"/Products/Details/{review_product_id}", timeout=20)
        assert_status(review_page, 200, "GET /Products/Details (review)")
        review_token = extract_token(review_page, "GET /Products/Details (review)")

        response = session.post(
            BASE + "/Products/AddReview",
            data={
                "productId": review_product_id,
                "rating": 99,
                "comment": "bad rating",
                "__RequestVerificationToken": review_token,
            },
            allow_redirects=False,
            timeout=20,
        )
        assert_status(response, (302, 303), "POST /Products/AddReview (invalid rating)")
        result["rating_out_of_range_rejected"] = not review_exists_with_comment(
            review_product_id, customer_email, "bad rating"
        )
        require(result["rating_out_of_range_rejected"], "POST /Products/AddReview: invalid rating was persisted")

        review_page = session.get(BASE + f"/Products/Details/{review_product_id}", timeout=20)
        assert_status(review_page, 200, "GET /Products/Details (review)")
        review_token = extract_token(review_page, "GET /Products/Details (review)")

        response = session.post(
            BASE + "/Products/AddReview",
            data={
                "productId": review_product_id,
                "rating": 5,
                "comment": "QA regression review",
                "__RequestVerificationToken": review_token,
            },
            allow_redirects=False,
            timeout=20,
        )
        assert_status(response, (302, 303), "POST /Products/AddReview (valid)")
        review = get_latest_review(review_product_id, customer_email)
        result["review_created"] = review
        require(review is not None, "POST /Products/AddReview: valid review was not created")
        require(
            review.get("Rating") == 5 and review.get("IsApproved") == 0,
            f"POST /Products/AddReview: expected pending 5-star review, got {review!r}",
        )

    # Admin regression: notification cache, inventory adjust UI, CSV BOM.
    admin_session = login("admin@tainghe.vn", "Admin@123")
    notif = admin_session.get(BASE + "/Admin/Orders/GetUnreadNotifications", timeout=20)
    assert_status(notif, 200, "GET /Admin/Orders/GetUnreadNotifications")
    notif_data = json_payload(notif, "GET /Admin/Orders/GetUnreadNotifications")
    require(isinstance(notif_data, list), "GET /Admin/Orders/GetUnreadNotifications: expected JSON array")
    cache_control = notif.headers.get("Cache-Control")
    result["notif_cache_control"] = cache_control
    require(
        isinstance(cache_control, str) and "no-store" in cache_control.lower(),
        f"GET /Admin/Orders/GetUnreadNotifications: cache-control not no-store: {cache_control!r}",
    )

    inv = admin_session.get(BASE + "/Admin/Inventory", timeout=20)
    assert_status(inv, 200, "GET /Admin/Inventory")
    result["inventory_adjust_form"] = "Điều chỉnh tồn kho" in inv.text
    require(result["inventory_adjust_form"], "GET /Admin/Inventory: adjust form missing")

    csv_response = admin_session.get(BASE + "/Admin/Orders/ExportCsv", timeout=30)
    assert_status(csv_response, 200, "GET /Admin/Orders/ExportCsv")
    result["csv_bom"] = csv_response.content.startswith(b"\xef\xbb\xbf")
    require(result["csv_bom"], "GET /Admin/Orders/ExportCsv: missing UTF-8 BOM")

    return result


def main():
    result = run()
    print(json.dumps(result, ensure_ascii=False, indent=2, default=str))


if __name__ == "__main__":
    try:
        main()
    except Exception as exc:
        print(f"E2E commerce regression FAILED: {exc}", file=sys.stderr)
        traceback.print_exc(file=sys.stderr)
        sys.exit(1)
