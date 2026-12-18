import json
import os
import sqlite3
import uuid
from pathlib import Path

import requests
from bs4 import BeautifulSoup

BASE = "http://localhost:5037"
# Canonical dev SQLite DB (relative connection string resolves against TaiNgheVN.Web, not CWD).
DB = Path(os.environ.get("TAINGHEVN_DB") or (Path(__file__).resolve().parents[1] / "TaiNgheVN.Web" / "TaiNgheVN.db"))


def token(session, path):
    r = session.get(BASE + path, timeout=20)
    soup = BeautifulSoup(r.text, "html.parser")
    el = soup.select_one('input[name="__RequestVerificationToken"]')
    return el.get("value") if el else None


def login(email, password):
    s = requests.Session()
    t = token(s, "/Account/Login")
    s.post(
        BASE + "/Account/Login",
        data={"Email": email, "Password": password, "RememberMe": "false", "__RequestVerificationToken": t},
        allow_redirects=False,
        timeout=20,
    )
    return s


def db():
    c = sqlite3.connect(DB, timeout=10)
    c.row_factory = sqlite3.Row
    return c


def main():
    result = {}
    s = login("khach@tainghe.vn", "User@123")

    # Reset cart.
    t = token(s, "/Cart")
    s.post(
        BASE + "/Cart/ClearJson",
        headers={"RequestVerificationToken": t},
        data={},
        timeout=20,
    )

    # C04/B5: variant guard + valid variant add.
    t = token(s, "/Products/Details/57")
    r = s.post(
        BASE + "/Cart/AddJson",
        headers={"RequestVerificationToken": t},
        data={"productId": 57, "variantId": 0, "quantity": 1},
        timeout=20,
    )
    result["variant_guard"] = r.json()

    t = token(s, "/Products/Details/57")
    r = s.post(
        BASE + "/Cart/AddJson",
        headers={"RequestVerificationToken": t},
        data={"productId": 57, "variantId": 99, "quantity": 1},
        timeout=20,
    )
    result["variant_add"] = r.json()

    # Clear and add a sub-500k item for shipping display + order flow.
    t = token(s, "/Cart")
    s.post(BASE + "/Cart/ClearJson", headers={"RequestVerificationToken": t}, data={}, timeout=20)
    t = token(s, "/Products/Details/48")
    r = s.post(
        BASE + "/Cart/AddJson",
        headers={"RequestVerificationToken": t},
        data={"productId": 48, "variantId": 82, "quantity": 1},
        timeout=20,
    )
    result["cheap_add"] = r.json()

    # Checkout page: server-rendered total should not include shipping.
    checkout = s.get(BASE + "/Checkout", timeout=20)
    soup = BeautifulSoup(checkout.text, "html.parser")
    grand = soup.select_one("#grandTotalEl")
    result["checkout_total"] = grand.get_text(strip=True) if grand else None
    result["checkout_ship_note"] = "thanh toán khi nhận hàng" in checkout.text

    # Place a COD order as JSON.
    t = token(s, "/Checkout")
    r = s.post(
        BASE + "/Checkout/PlaceOrderJson",
        headers={"RequestVerificationToken": t, "X-Idempotency-Key": str(uuid.uuid4())},
        json={
            "ShippingName": "QA Regression",
            "ShippingAddress": "123 Duong Test, Quan 1",
            "ShippingPhone": "0901234567",
            "PaymentMethod": "COD",
        },
        timeout=30,
    )
    order_json = r.json()
    result["place_order"] = order_json
    order_id = order_json.get("orderId")

    if order_id:
        c = db()
        row = c.execute("SELECT Id, Status, Total, DiscountedTotal FROM Orders WHERE Id=?", (order_id,)).fetchone()
        result["order_db"] = dict(row) if row else None
        c.close()

        detail = s.get(BASE + f"/Account/OrderDetails/{order_id}", timeout=20)
        result["order_detail_pending"] = "Chờ xử lý" in detail.text
        result["cancel_button"] = "Hủy đơn" in detail.text

        t = token(s, f"/Account/OrderDetails/{order_id}")
        s.post(
            BASE + f"/Account/CancelOrder/{order_id}",
            data={"id": order_id, "__RequestVerificationToken": t},
            allow_redirects=False,
            timeout=20,
        )
        c = db()
        row = c.execute("SELECT Id, Status FROM Orders WHERE Id=?", (order_id,)).fetchone()
        result["order_after_cancel"] = dict(row) if row else None
        c.close()

    # C16/B6: review pending + rating validation.
    t = token(s, "/Products/Details/25")
    r = s.post(
        BASE + "/Products/AddReview",
        data={"productId": 25, "rating": 5, "comment": "QA regression review", "__RequestVerificationToken": t},
        allow_redirects=False,
        timeout=20,
    )
    c = db()
    review = c.execute(
        "SELECT Id, Rating, IsApproved FROM Reviews WHERE ProductId=25 AND UserId=(SELECT Id FROM AspNetUsers WHERE Email='khach@tainghe.vn') ORDER BY Id DESC LIMIT 1"
    ).fetchone()
    result["review_created"] = dict(review) if review else None
    c.close()

    t = token(s, "/Products/Details/25")
    s.post(
        BASE + "/Products/AddReview",
        data={"productId": 25, "rating": 99, "comment": "bad rating", "__RequestVerificationToken": t},
        allow_redirects=False,
        timeout=20,
    )
    c = db()
    bad = c.execute(
        "SELECT COUNT(*) FROM Reviews WHERE ProductId=25 AND UserId=(SELECT Id FROM AspNetUsers WHERE Email='khach@tainghe.vn') AND Comment='bad rating'"
    ).fetchone()[0]
    result["rating_out_of_range_rejected"] = bad == 0
    c.close()

    # Admin regression: notification cache, inventory adjust UI, CSV BOM.
    a = login("admin@tainghe.vn", "Admin@123")
    notif = a.get(BASE + "/Admin/Orders/GetUnreadNotifications", timeout=20)
    result["notif_cache_control"] = notif.headers.get("Cache-Control")
    inv = a.get(BASE + "/Admin/Inventory", timeout=20)
    result["inventory_adjust_form"] = "Điều chỉnh tồn kho" in inv.text
    csv = a.get(BASE + "/Admin/Orders/ExportCsv", timeout=30)
    result["csv_bom"] = csv.content.startswith(b"\xef\xbb\xbf")

    print(json.dumps(result, ensure_ascii=False, indent=2, default=str))


if __name__ == "__main__":
    main()
