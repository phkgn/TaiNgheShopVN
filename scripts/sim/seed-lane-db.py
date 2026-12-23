#!/usr/bin/env python3
"""Clone the Golden SQLite DB into a simulation lane DB and seed isolated accounts/fixtures."""

from __future__ import annotations

import argparse
import json
import os
import sqlite3
import uuid
from datetime import datetime, timedelta, timezone


def utc_iso(dt: datetime) -> str:
    return dt.strftime("%Y-%m-%d %H:%M:%S")


def clone_db(source: str, dest: str) -> None:
    os.makedirs(os.path.dirname(os.path.abspath(dest)), exist_ok=True)
    for ext in ("", "-wal", "-shm"):
        p = dest + ext
        if os.path.exists(p):
            os.remove(p)

    src_uri = f"file:{os.path.abspath(source)}?mode=ro"
    src_conn = sqlite3.connect(src_uri, uri=True)
    dst_conn = sqlite3.connect(dest)
    try:
        src_conn.backup(dst_conn)
    finally:
        dst_conn.close()
        src_conn.close()


def ensure_user(
    cur: sqlite3.Cursor,
    email: str,
    full_name: str,
    password_hash: str,
    role_ids: list[str],
    membership_points: int = 2000,
    address: str = "45 Lê Lợi, Phường Bến Nghé, Quận 1, TP. Hồ Chí Minh",
    phone: str = "0901234567",
) -> str:
    norm = email.upper()
    row = cur.execute(
        "SELECT Id FROM AspNetUsers WHERE NormalizedEmail = ?", (norm,)
    ).fetchone()
    if row:
        user_id = row[0]
        cur.execute(
            "UPDATE AspNetUsers SET TwoFactorEnabled = 0, LockoutEnabled = 1, LockoutEnd = NULL, AccessFailedCount = 0 WHERE Id = ?",
            (user_id,),
        )
    else:
        user_id = str(uuid.uuid4())
        cur.execute(
            """
            INSERT INTO AspNetUsers (
                Id, FullName, Address, MembershipPoints, UserName, NormalizedUserName,
                Email, NormalizedEmail, EmailConfirmed, PasswordHash, SecurityStamp,
                ConcurrencyStamp, PhoneNumber, PhoneNumberConfirmed, TwoFactorEnabled,
                LockoutEnd, LockoutEnabled, AccessFailedCount, PointsDebt
            ) VALUES (?, ?, ?, ?, ?, ?, ?, ?, 1, ?, ?, ?, ?, 1, 0, NULL, 1, 0, 0)
            """,
            (
                user_id,
                full_name,
                address,
                membership_points,
                email,
                norm,
                email,
                norm,
                password_hash,
                str(uuid.uuid4()).replace("-", "").upper(),
                str(uuid.uuid4()),
                phone,
            ),
        )

    for role_id in role_ids:
        exists = cur.execute(
            "SELECT 1 FROM AspNetUserRoles WHERE UserId = ? AND RoleId = ?",
            (user_id, role_id),
        ).fetchone()
        if not exists:
            cur.execute(
                "INSERT INTO AspNetUserRoles (UserId, RoleId) VALUES (?, ?)",
                (user_id, role_id),
            )
    return user_id


def add_address(
    cur: sqlite3.Cursor,
    user_id: str,
    receiver_name: str,
    phone: str,
    detail: str,
    is_default: int = 1,
) -> int:
    now = utc_iso(datetime.now(timezone.utc))
    cur.execute(
        """
        INSERT INTO UserAddresses (
            UserId, ReceiverName, Phone, Province, District, Ward, Detail, IsDefault, CreatedAt
        ) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?)
        """,
        (
            user_id,
            receiver_name,
            phone,
            "Thành phố Hồ Chí Minh",
            "Quận 1",
            "Phường Bến Nghé",
            detail,
            is_default,
            now,
        ),
    )
    return int(cur.lastrowid)


def add_delivered_order(
    cur: sqlite3.Cursor,
    user_id: str,
    shipping_name: str,
    product_id: int,
    variant_id: int,
    variant_info: str,
    unit_price: int,
    days_ago: int,
    qty: int = 1,
) -> int:
    order_dt = datetime.now(timezone.utc) - timedelta(days=days_ago)
    total = unit_price * qty
    points = total // 10000
    cur.execute(
        """
        INSERT INTO Orders (
            OrderDate, Total, DiscountedTotal, DiscountPercent, CouponCode,
            CouponDiscountPercent, PointsEarned, Status, ShippingName, ShippingAddress,
            ShippingPhone, PaymentMethod, UserId, IsReadByAdmin, CouponDiscountAmount,
            MembershipDiscountAmount, ShippingFee, PaidAmount, PaidAtUtc, PaymentStatus,
            RefundedAmount, ShippingDistrict, ShippingEstimatedDays, ShippingProvince, ShippingZone
        ) VALUES (?, ?, ?, 0, NULL, 0, ?, 'Delivered', ?, ?, '0901234567', 'COD', ?, 1, 0, 0, 0, ?, ?, 'Paid', 0, 'Quận 1', '1-2 ngày', 'Thành phố Hồ Chí Minh', 'Nội thành')
        """,
        (
            utc_iso(order_dt),
            total,
            total,
            points,
            shipping_name,
            "45 Lê Lợi, Phường Bến Nghé, Quận 1, TP. Hồ Chí Minh",
            user_id,
            total,
            utc_iso(order_dt),
        ),
    )
    order_id = int(cur.lastrowid)
    cur.execute(
        """
        INSERT INTO OrderItems (
            OrderId, ProductId, Quantity, ReturnedQuantity, UnitPrice, VariantId, VariantInfo
        ) VALUES (?, ?, ?, 0, ?, ?, ?)
        """,
        (order_id, product_id, qty, unit_price, variant_id, variant_info),
    )
    return order_id


def add_pending_cod_order(
    cur: sqlite3.Cursor,
    user_id: str,
    shipping_name: str,
    product_id: int,
    variant_id: int,
    variant_info: str,
    unit_price: int,
) -> int:
    now = utc_iso(datetime.now(timezone.utc))
    cur.execute(
        """
        INSERT INTO Orders (
            OrderDate, Total, DiscountedTotal, DiscountPercent, CouponCode,
            CouponDiscountPercent, PointsEarned, Status, ShippingName, ShippingAddress,
            ShippingPhone, PaymentMethod, UserId, IsReadByAdmin, CouponDiscountAmount,
            MembershipDiscountAmount, ShippingFee, PaidAmount, PaidAtUtc, PaymentStatus,
            RefundedAmount, ShippingDistrict, ShippingEstimatedDays, ShippingProvince, ShippingZone
        ) VALUES (?, ?, ?, 0, NULL, 0, 0, 'Pending', ?, ?, '0908887776', 'COD', ?, 0, 0, 0, 0, NULL, NULL, 'Unpaid', 0, 'Quận 1', '1-2 ngày', 'Thành phố Hồ Chí Minh', 'Nội thành')
        """,
        (
            now,
            unit_price,
            unit_price,
            shipping_name,
            "99 Nguyễn Huệ, Quận 1, TP. Hồ Chí Minh",
            user_id,
        ),
    )
    order_id = int(cur.lastrowid)
    cur.execute(
        """
        INSERT INTO OrderItems (
            OrderId, ProductId, Quantity, ReturnedQuantity, UnitPrice, VariantId, VariantInfo
        ) VALUES (?, ?, 1, 0, ?, ?, ?)
        """,
        (order_id, product_id, unit_price, variant_id, variant_info),
    )
    return order_id


def seed_lane(dest: str, lane: int) -> dict:
    conn = sqlite3.connect(dest)
    cur = conn.cursor()

    roles = {
        name: rid
        for rid, name in cur.execute("SELECT Id, Name FROM AspNetRoles").fetchall()
    }
    cust_hash_row = cur.execute(
        "SELECT PasswordHash FROM AspNetUsers WHERE NormalizedEmail = 'KHACH@TAINGHE.VN'"
    ).fetchone()
    admin_hash_row = cur.execute(
        "SELECT PasswordHash FROM AspNetUsers WHERE NormalizedEmail = 'ADMIN@TAINGHE.VN'"
    ).fetchone()
    if not cust_hash_row or not admin_hash_row:
        raise RuntimeError("Golden DB missing khach@tainghe.vn or admin@tainghe.vn")

    cust_hash = cust_hash_row[0]
    admin_hash = admin_hash_row[0]

    # Disable 2FA on cloned admin/staff accounts so automated tests don't block on 2FA
    cur.execute("UPDATE AspNetUsers SET TwoFactorEnabled = 0")

    accounts: dict[str, dict] = {}
    fixtures: dict[str, object] = {}

    if lane == 0:
        uid_c = ensure_user(cur, "sim-ui-cust@test.local", "UI Customer", cust_hash, [roles["Customer"]])
        ensure_user(cur, "sim-ui-mgr@test.local", "UI Manager", admin_hash, [roles["Manager"]])
        ensure_user(cur, "sim-ui-admin@test.local", "UI Admin", admin_hash, [roles["Admin"]])
        addr_id = add_address(cur, uid_c, "UI Customer", "0901111000", "123 Lê Lợi, Quận 1")
        ord_id = add_delivered_order(cur, uid_c, "UI Customer", 8, 13, "Đen - Mặc định", 10390000, days_ago=2)
        accounts = {
            "customer": {"email": "sim-ui-cust@test.local", "password": "User@123", "userId": uid_c},
            "manager": {"email": "sim-ui-mgr@test.local", "password": "Admin@123"},
            "admin": {"email": "sim-ui-admin@test.local", "password": "Admin@123"},
        }
        fixtures = {"ui_customer_address_id": addr_id, "ui_delivered_order_id": ord_id}

    elif lane == 1:
        uid_4 = ensure_user(cur, "sim-f04@test.local", "Sim F04 API", cust_hash, [roles["Customer"]])
        accounts = {
            "F04": {"email": "sim-f04@test.local", "password": "User@123", "userId": uid_4}
        }

    elif lane == 2:
        uid_7 = ensure_user(cur, "sim-f07@test.local", "Sim F07 Merge", cust_hash, [roles["Customer"]])
        now = utc_iso(datetime.now(timezone.utc))
        cur.execute("INSERT INTO UserCarts (UserId, UpdatedDate) VALUES (?, ?)", (uid_7, now))
        cart_id = int(cur.lastrowid)
        cur.execute(
            "INSERT INTO UserCartItems (UserCartId, ProductId, VariantId, Quantity, AddedDate) VALUES (?, 12, 20, 1, ?)",
            (cart_id, now),
        )
        uid_8 = ensure_user(cur, "sim-f08@test.local", "Sim F08 Account", cust_hash, [roles["Customer"]])
        addr_8 = add_address(cur, uid_8, "Sim F08 Account", "0902222008", "88 Hai Bà Trưng, Quận 1")
        accounts = {
            "F06": {"email": "sim-f06@test.local", "password": "SimUser@123", "note": "register fresh during test"},
            "F07": {"email": "sim-f07@test.local", "password": "User@123", "userId": uid_7},
            "F08": {"email": "sim-f08@test.local", "password": "User@123", "userId": uid_8},
        }
        fixtures = {"f07_preseeded_cart_product_id": 12, "f07_preseeded_cart_variant_id": 20, "f08_address_id": addr_8}

    elif lane == 3:
        for fid, name in [("F09", "Sim F09 Happy"), ("F10", "Sim F10 Bank"), ("F11", "Sim F11 Remorse"), ("F12", "Sim F12 Review")]:
            email = f"sim-{fid.lower()}@test.local"
            uid = ensure_user(cur, email, name, cust_hash, [roles["Customer"]])
            addr_id = add_address(cur, uid, name, "0903333000", f"100 Đường {fid}, Quận 1")
            accounts[fid] = {"email": email, "password": "User@123", "userId": uid, "addressId": addr_id}
        ord_12 = add_delivered_order(cur, accounts["F12"]["userId"], "Sim F12 Review", 8, 13, "Đen - Mặc định", 10390000, days_ago=2)
        fixtures = {"f12_delivered_order_id": ord_12, "f12_delivered_product_id": 8}

    elif lane == 4:
        uid_13c = ensure_user(cur, "sim-f13-cust@test.local", "Sim F13 Cust", cust_hash, [roles["Customer"]])
        add_address(cur, uid_13c, "Sim F13 Cust", "0904444013", "13 Trần Hưng Đạo, Quận 1")
        uid_13m = ensure_user(cur, "sim-f13-mgr@test.local", "Sim F13 Mgr", admin_hash, [roles["Manager"]])

        uid_14c = ensure_user(cur, "sim-f14-cust@test.local", "Sim F14 Cust", cust_hash, [roles["Customer"]])
        add_address(cur, uid_14c, "Sim F14 Cust", "0904444014", "14 Pasteur, Quận 1")
        uid_14m = ensure_user(cur, "sim-f14-mgr@test.local", "Sim F14 Mgr", admin_hash, [roles["Manager"]])
        uid_14a = ensure_user(cur, "sim-f14-admin@test.local", "Sim F14 Admin", admin_hash, [roles["Admin"]])
        ord_14_ok = add_delivered_order(cur, uid_14c, "Sim F14 Cust", 9, 15, "Đen - Mặc định", 9490000, days_ago=2)
        ord_14_old = add_delivered_order(cur, uid_14c, "Sim F14 Cust", 10, 17, "Đen - Mặc định", 11490000, days_ago=15)

        uid_15m = ensure_user(cur, "sim-f15-mgr@test.local", "Sim F15 Mgr", admin_hash, [roles["Manager"]])
        uid_15c = ensure_user(cur, "sim-f15-cust@test.local", "Sim F15 Cust", cust_hash, [roles["Customer"]])
        add_address(cur, uid_15c, "Sim F15 Cust", "0904444015", "15 Cách Mạng Tháng 8, Quận 3")

        accounts = {
            "F13_customer": {"email": "sim-f13-cust@test.local", "password": "User@123", "userId": uid_13c},
            "F13_manager": {"email": "sim-f13-mgr@test.local", "password": "Admin@123", "userId": uid_13m},
            "F14_customer": {"email": "sim-f14-cust@test.local", "password": "User@123", "userId": uid_14c},
            "F14_manager": {"email": "sim-f14-mgr@test.local", "password": "Admin@123", "userId": uid_14m},
            "F14_admin": {"email": "sim-f14-admin@test.local", "password": "Admin@123", "userId": uid_14a},
            "F15_manager": {"email": "sim-f15-mgr@test.local", "password": "Admin@123", "userId": uid_15m},
            "F15_customer": {"email": "sim-f15-cust@test.local", "password": "User@123", "userId": uid_15c},
        }
        fixtures = {
            "f14_eligible_order_id": ord_14_ok,
            "f14_eligible_product_id": 9,
            "f14_expired_order_id": ord_14_old,
            "f14_expired_product_id": 10,
        }

    elif lane == 5:
        uid_16m = ensure_user(cur, "sim-f16-mgr@test.local", "Sim F16 Mgr", admin_hash, [roles["Manager"]])
        uid_17a = ensure_user(cur, "sim-f17-admin@test.local", "Sim F17 Admin", admin_hash, [roles["Admin"]])
        uid_18a = ensure_user(cur, "sim-f18-admin@test.local", "Sim F18 Admin", admin_hash, [roles["Admin"]])
        uid_18v = ensure_user(cur, "sim-f18-victim@test.local", "Sim F18 Victim", cust_hash, [roles["Customer"]])
        accounts = {
            "F16_manager": {"email": "sim-f16-mgr@test.local", "password": "Admin@123", "userId": uid_16m},
            "F17_admin": {"email": "sim-f17-admin@test.local", "password": "Admin@123", "userId": uid_17a},
            "F18_admin": {"email": "sim-f18-admin@test.local", "password": "Admin@123", "userId": uid_18a},
            "F18_victim": {"email": "sim-f18-victim@test.local", "password": "User@123", "userId": uid_18v},
        }

    elif lane == 6:
        uid_19 = ensure_user(cur, "sim-f19@test.local", "Sim F19 Breaker", cust_hash, [roles["Customer"]])
        add_address(cur, uid_19, "Sim F19 Breaker", "0906666019", "19 Võ Văn Tần, Quận 3")
        uid_20a = ensure_user(cur, "sim-f20-a@test.local", "Sim F20 Attacker", cust_hash, [roles["Customer"]])
        uid_20b = ensure_user(cur, "sim-f20-b@test.local", "Sim F20 Victim", cust_hash, [roles["Customer"]])
        addr_20b = add_address(cur, uid_20b, "Sim F20 Victim", "0906666020", "20 Điện Biên Phủ, Quận 3")
        ord_20b = add_pending_cod_order(cur, uid_20b, "Sim F20 Victim", 5, 9, "Đen - Mặc định", 2990000)

        yesterday = utc_iso(datetime.now(timezone.utc) - timedelta(days=1))
        next_month = utc_iso(datetime.now(timezone.utc) + timedelta(days=30))
        cur.execute(
            "INSERT INTO Coupons (Code, DiscountPercent, MinOrderAmount, MaxUsage, TimesUsed, ExpiryDate, IsActive, MaxDiscountAmount) VALUES ('SIMEXPIRED', 15, 0, 100, 0, ?, 1, 0)",
            (yesterday,),
        )
        cur.execute(
            "INSERT INTO Coupons (Code, DiscountPercent, MinOrderAmount, MaxUsage, TimesUsed, ExpiryDate, IsActive, MaxDiscountAmount) VALUES ('SIMMAXED', 15, 0, 1, 1, ?, 1, 0)",
            (next_month,),
        )
        accounts = {
            "F19": {"email": "sim-f19@test.local", "password": "User@123", "userId": uid_19},
            "F20_a": {"email": "sim-f20-a@test.local", "password": "User@123", "userId": uid_20a},
            "F20_b": {"email": "sim-f20-b@test.local", "password": "User@123", "userId": uid_20b},
        }
        fixtures = {
            "f19_expired_coupon": "SIMEXPIRED",
            "f19_maxed_coupon": "SIMMAXED",
            "f20_victim_order_id": ord_20b,
            "f20_victim_address_id": addr_20b,
        }

    conn.commit()
    conn.close()
    return {"accounts": accounts, "fixtures": fixtures}


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--source", required=True)
    parser.add_argument("--dest", required=True)
    parser.add_argument("--lane", type=int, required=True, choices=range(0, 7))
    args = parser.parse_args()

    clone_db(args.source, args.dest)
    result = seed_lane(args.dest, args.lane)
    print(json.dumps(result, ensure_ascii=False))


if __name__ == "__main__":
    main()
