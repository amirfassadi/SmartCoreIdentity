"""Private login, BFF session, Business membership and failure acceptance."""
import concurrent.futures
import json
import os
import re
import secrets
import subprocess
import time
import urllib.error
import urllib.request
import uuid
from datetime import datetime, timedelta, timezone
from http.cookies import SimpleCookie
from pathlib import Path
from bff_test_ports import araz_origin, business_port, identity_origin


def business_checks(root, private, tls, env, identity_env, dotnet, owner_one_email, owner_one_password, admin_connection, role, business_control):
    origin = araz_origin()
    business_origin = f"http://127.0.0.1:{business_port()}"
    business_root = root.parent / "SmartCoreBusiness"
    araz_root = root.parent / "arazgoldgalery"
    fixture_script = business_root / "tests/businessAccountFixture.js"

    def child_environment(values=None):
        allowed = {
            "PATH", "SYSTEMROOT", "WINDIR", "HOMEDRIVE", "HOMEPATH", "USERPROFILE",
            "LOCALAPPDATA", "APPDATA", "TEMP", "TMP", "DOTNET_ROOT", "DOTNET_CLI_HOME",
            "NUGET_PACKAGES",
        }
        result = {key: value for key, value in os.environ.items() if key in allowed}
        result.update(values or {})
        return result

    def owner_environment():
        values = {
            "BUSINESS_ENVIRONMENT": os.environ["BUSINESS_ENVIRONMENT"],
            "BUSINESS_IDENTITY_ORIGIN": os.environ["BUSINESS_IDENTITY_ORIGIN"],
            "BUSINESS_IDENTITY_OWNER_PROVISIONING_KEY": os.environ["BUSINESS_IDENTITY_OWNER_PROVISIONING_KEY"],
            "BUSINESS_OWNER_PROVISIONING_DATABASE_URL": os.environ["BUSINESS_OWNER_PROVISIONING_DATABASE_URL"],
        }
        environment = child_environment(values)
        operator_command = ["whoami.exe", "/user", "/fo", "csv", "/nh"] if os.name == "nt" else ["whoami"]
        operator = subprocess.run(
            operator_command, text=True, capture_output=True, timeout=10, env=environment,
        )
        assert operator.returncode == 0 and operator.stdout.strip(), "Could not resolve the test operator identity."
        if os.name == "nt":
            match = re.search(r"\bS-\d+(?:-\d+)+\b", operator.stdout)
            assert match, "Could not resolve the test operator SID."
            operator_id = match.group(0)
        else:
            operator_id = operator.stdout.strip()
        values["BUSINESS_OWNER_PROVISIONING_ALLOWED_OPERATORS"] = operator_id
        return child_environment(values)

    def business_fixture(action, **values):
        result = subprocess.run(
            ["node", str(fixture_script)],
            input=json.dumps({
                "action": action,
                "adminConnection": admin_connection,
                "identityConnection": os.environ["SMARTCORE_TEST_IDENTITY_DATABASE_URL"],
                "role": role,
                **values,
            }),
            text=True, capture_output=True, timeout=30, env=child_environment(),
        )
        assert result.returncode == 0, (
            f"Disposable Business fixture operation failed ({result.stderr.strip() or 'no diagnostic'})."
        )
        return json.loads(result.stdout)

    def call(opener, address, path, body=None, headers=None, method=None):
        request = urllib.request.Request(
            address + path,
            data=None if body is None else json.dumps(body).encode(),
            method=method or ("GET" if body is None else "POST"),
            headers={"Content-Type": "application/json", **(headers or {})},
        )
        try:
            response = opener.open(request, timeout=30)
        except urllib.error.HTTPError as error:
            response = error
        raw = response.read()
        data = json.loads(raw) if raw else None
        return response.status, data, response.headers

    def trusted(path, body=None, headers=None):
        return call(private, identity_origin(), path, body, headers)

    def create_account(label, mobile=False):
        contact = "+989" + f"{secrets.randbelow(1_000_000_000):09d}" if mobile else secrets.token_hex(12) + "@example.test"
        password = "TEST-ONLY " + secrets.token_urlsafe(24)
        binding = secrets.token_urlsafe(32)
        contact_field = {"mobile": contact} if mobile else {"email": contact}
        status, pending, _ = trusted("/auth/register", {
            **contact_field, "password": password, "displayName": "TEST-ONLY " + label,
            "bindingSecret": binding,
        }, {"Idempotency-Key": secrets.token_urlsafe(32)})
        assert status == 202
        status, inbox, _ = trusted(
            "/dev/inbox/" + pending["verificationSessionId"],
            headers={"X-Dev-Inbox-Key": identity_env["Identity__DevInboxKey"]},
        )
        assert status == 200
        proof = {
            "verificationSessionId": pending["verificationSessionId"],
            "code": inbox["code"],
            "bindingSecret": binding,
        }
        assert trusted("/auth/register/verify", proof)[0] == 201
        business_fixture(
            "resolve-ready-person",
            identityConnection=os.environ["SMARTCORE_TEST_IDENTITY_DATABASE_URL"],
            contact=contact.lower(),
        )
        status, state, _ = trusted("/auth/register/verify", proof)
        assert status == 200 and state["status"] == "Ready", (
            "TEST-ONLY Identity registration did not reach Ready through its verified registration proof."
        )
        return contact, password

    owner_one_contact, owner_one_password = create_account("first business owner", mobile=True)
    owner_two_contact, owner_two_password = create_account("second business owner", mobile=True)
    customer_email, customer_password = create_account("shared customer")
    invitation_approval_contact, invitation_approval_password = create_account("invitation approval customer", mobile=True)
    invitation_rejection_contact, invitation_rejection_password = create_account("invitation rejection customer", mobile=True)
    pending_access_contact, pending_access_password = create_account("pending access customer", mobile=True)
    invitation_new_user_contact = "+989" + f"{secrets.randbelow(1_000_000_000):09d}"
    invitation_new_user_password = "TEST-ONLY " + secrets.token_urlsafe(24)
    people = {}
    for label, contact in {
        "ownerOne": owner_one_contact.lower(),
        "ownerTwo": owner_two_contact.lower(),
        "customer": customer_email.lower(),
        "invitationApproval": invitation_approval_contact.lower(),
        "invitationRejection": invitation_rejection_contact.lower(),
        "pendingAccess": pending_access_contact.lower(),
    }.items():
        people[label] = business_fixture(
            "resolve-ready-person",
            identityConnection=os.environ["SMARTCORE_TEST_IDENTITY_DATABASE_URL"],
            contact=contact,
        )["personId"]

    def owner_command(person_id, business_id, operation_id, display_name):
        return [
            "node", str(business_root / "scripts/provisionOwner.js"),
            "--operation-id", operation_id,
            "--person-id", person_id,
            "--business-id", business_id,
            "--display-name", display_name,
        ]

    def run_owner_command(person_id, business_id, operation_id, display_name, expected_code=None):
        result = subprocess.run(
            owner_command(person_id, business_id, operation_id, display_name),
            text=True, capture_output=True, timeout=30,
            env=owner_environment(),
        )
        if expected_code is None:
            assert result.returncode == 0, "Owner provisioning command failed."
            return json.loads(result.stdout)
        assert result.returncode != 0 and f"({expected_code})" in result.stderr
        return None

    business_one, business_two = str(uuid.uuid4()), str(uuid.uuid4())
    operation_one, operation_two = str(uuid.uuid4()), str(uuid.uuid4())
    business_names = {
        business_one: "TEST-ONLY Araz store",
        business_two: "TEST-ONLY Faghihyar institution",
    }

    owner_provisioning_processes = [
        subprocess.Popen(
            owner_command(people["ownerOne"], business_one, operation_one, business_names[business_one]),
            text=True, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
            env=owner_environment(),
        )
        for _ in range(2)
    ]
    concurrent_results = []
    for process in owner_provisioning_processes:
        stdout, stderr = process.communicate(timeout=30)
        assert process.returncode == 0, f"Concurrent owner provisioning failed ({stderr.strip() or 'no diagnostic'})."
        concurrent_results.append(json.loads(stdout))
    assert sorted(result["status"] for result in concurrent_results) == ["created", "replayed"]

    created = run_owner_command(
        people["ownerTwo"], business_two, operation_two, business_names[business_two],
    )
    replayed = run_owner_command(
        people["ownerTwo"], business_two, operation_two, business_names[business_two],
    )
    assert created == {"status": "created", "businessId": business_two}
    assert replayed == {"status": "replayed", "businessId": business_two}

    run_owner_command(
        people["ownerOne"], business_one, operation_one, "TEST-ONLY changed payload",
        expected_code="IDEMPOTENCY_CONFLICT",
    )
    conflict_operation = str(uuid.uuid4())
    run_owner_command(
        people["ownerTwo"], business_one, conflict_operation, "TEST-ONLY owner replacement",
        expected_code="BUSINESS_ID_CONFLICT",
    )
    invalid_person_operation, invalid_business = str(uuid.uuid4()), str(uuid.uuid4())
    run_owner_command(
        str(uuid.uuid4()), invalid_business, invalid_person_operation, "TEST-ONLY invalid person",
        expected_code="PERSON_NOT_READY",
    )
    business_fixture(
        "add-customer",
        adminConnection=admin_connection,
        businessIds=[business_one],
        personId=people["customer"],
    )
    seeded = {"businessIds": [business_one, business_two], "personIds": people}
    inventory_e2e = os.environ.get("SMARTCORE_INVENTORY_WRITE_E2E") == "yes"
    inventory_reference_id = str(uuid.uuid4())
    foreign_inventory_reference_id = str(uuid.uuid4())
    inventory_root = root.parent / "SmartCoreInventory"
    capability_root = root.parent / "SmartCoreBusinessCapability"

    def provision_inventory_reference(target_business, reference_id, actor_person_id):
        result = subprocess.run(
            ["node", str(capability_root / "scripts/provisionInventoryReferenceTest.js")],
            text=True, capture_output=True, timeout=30,
            env=child_environment({
                "COMMERCE_TEST_PROVISIONING_DATABASE_URL": os.environ["SMARTCORE_COMMERCE_TEST_ADMIN_DATABASE_URL"],
                "COMMERCE_TEST_BUSINESS_ID": target_business,
                "COMMERCE_TEST_REFERENCE_ID": reference_id,
                "COMMERCE_TEST_REFERENCE_TYPE": "PRODUCT",
                "COMMERCE_TEST_UNIT": "g",
                "COMMERCE_TEST_QUANTITY_STEP": "0.001",
                "COMMERCE_TEST_ACTOR_PERSON_ID": actor_person_id,
            }),
        )
        assert result.returncode == 0, "Isolated Commerce test reference provisioning failed."

    def inventory_state(target_business, target_item=None):
        result = subprocess.run(
            ["node", str(inventory_root / "tests/inventoryOwnerHttpFixture.js")],
            input=json.dumps({
                "adminConnection": os.environ["SMARTCORE_INVENTORY_TEST_ADMIN_DATABASE_URL"],
                "businessId": target_business,
                **({"itemId": target_item} if target_item else {}),
            }),
            text=True, capture_output=True, timeout=30, env=child_environment(),
        )
        assert result.returncode == 0, "Isolated Inventory database inspection failed."
        return json.loads(result.stdout)

    if inventory_e2e:
        provision_inventory_reference(business_one, inventory_reference_id, people["ownerOne"])
        provision_inventory_reference(business_two, foreign_inventory_reference_id, people["ownerTwo"])

    audit = business_fixture(
        "owner-provisioning-audit",
        adminConnection=admin_connection,
        requestIds=[operation_one, operation_two, conflict_operation, invalid_person_operation],
    )
    assert len([row for row in audit if row["request_id"] == operation_one and row["outcome"] == "Succeeded"]) == 1
    assert any(row["request_id"] == operation_one and row["reason_code"] == "IDEMPOTENCY_CONFLICT" for row in audit)
    assert any(row["request_id"] == conflict_operation and row["reason_code"] == "BUSINESS_ID_CONFLICT" for row in audit)
    assert any(row["request_id"] == invalid_person_operation and row["reason_code"] == "PERSON_NOT_READY" for row in audit)

    status, eligibility, _ = call(private, identity_origin(), "/internal/owner-provisioning/eligibility/" + people["ownerOne"])
    assert status == 404
    status, eligibility, _ = call(private, identity_origin(), "/internal/owner-provisioning/eligibility/" + people["ownerOne"],
        headers={"X-Owner-Provisioning-Key": os.environ["SMARTCORE_IDENTITY_OWNER_PROVISIONING_KEY"]})
    assert status == 200 and eligibility["status"] == "Ready"
    assert eligibility["organizationId"] != business_one

    owner_store = business_fixture(
        "business-exists", adminConnection=admin_connection,
        businessIds=[business_one, business_two, invalid_business],
    )
    assert owner_store == {"businessIds": sorted([business_one, business_two])}
    assert len(set(people.values())) == len(people)

    class Browser:
        def __init__(self):
            self.cookies = {}
            self.csrf_token = None

        def request(self, path, body=None, extra_headers=None):
            headers = {
                "Origin": origin,
                "Sec-Fetch-Site": "same-origin",
                "Cookie": "; ".join(name + "=" + value for name, value in self.cookies.items()),
            }
            if self.csrf_token:
                headers["X-CSRF-Token"] = self.csrf_token
            headers.update(extra_headers or {})
            status, data, fields = call(tls, origin, path, body, headers, "POST")
            for value in fields.get_all("Set-Cookie", []):
                parsed = SimpleCookie()
                parsed.load(value)
                for name, cookie in parsed.items():
                    if cookie.value:
                        self.cookies[name] = cookie.value
                    else:
                        self.cookies.pop(name, None)
            return status, data, fields

        def csrf(self):
            headers = {
                "Origin": origin,
                "Sec-Fetch-Site": "same-origin",
                "Cookie": "; ".join(name + "=" + value for name, value in self.cookies.items()),
            }
            status, data, fields = call(tls, origin, "/bff/csrf", headers=headers, method="GET")
            assert status == 200 and isinstance(data.get("requestToken"), str)
            for value in fields.get_all("Set-Cookie", []):
                parsed = SimpleCookie()
                parsed.load(value)
                for name, cookie in parsed.items():
                    if cookie.value:
                        self.cookies[name] = cookie.value
                    else:
                        self.cookies.pop(name, None)
            self.csrf_token = data["requestToken"]

        def login(self, email, password):
            self.csrf()
            field = "mobile" if email.startswith("+") else "email"
            status, data, _ = self.request("/bff/login", {field: email, "password": password})
            assert status == 200 and set(data) == {"person"}
            self.csrf()

        def business(self, business_id, extra_headers=None, extra_body=None):
            body = {"businessId": business_id, **(extra_body or {})}
            return self.request("/bff/business/read", body, extra_headers)

        def businesses(self, extra_body=None, extra_headers=None):
            return self.request("/bff/business/list", extra_body or {}, extra_headers)

    anonymous = Browser()
    anonymous.csrf()
    assert anonymous.business(seeded["businessIds"][0])[0] == 401
    anonymous.csrf()
    anonymous_listing = anonymous.businesses()
    assert anonymous_listing[0] == 401, f"Anonymous Business listing returned {anonymous_listing[0]} ({anonymous_listing[1]})."
    assert "__Host-smartcore-session" not in anonymous.cookies

    invalid = Browser()
    invalid.cookies["__Host-smartcore-session"] = "A" * 64
    invalid.csrf()
    assert invalid.business(seeded["businessIds"][0])[0] == 401
    invalid.csrf()
    assert invalid.businesses()[0] == 401
    assert "__Host-smartcore-session" not in invalid.cookies

    # Requests lacking the authenticated BFF service signature cannot enter the adapter.
    unsigned = urllib.request.Request(
        business_origin + "/v1/businesses/" + business_one,
        headers={"X-Person-Id": people["ownerOne"], "X-Role": "OWNER"},
    )
    try:
        response = urllib.request.build_opener(urllib.request.ProxyHandler({})).open(unsigned, timeout=5)
    except urllib.error.HTTPError as error:
        response = error
    assert response.status == 401 and response.read() == b""
    unsigned_list = urllib.request.Request(
        business_origin + "/v1/businesses",
        headers={"X-Person-Id": people["ownerOne"], "X-Role": "OWNER"},
    )
    try:
        response = urllib.request.build_opener(urllib.request.ProxyHandler({})).open(unsigned_list, timeout=5)
    except urllib.error.HTTPError as error:
        response = error
    assert response.status == 401 and response.read() == b""

    owner_one = Browser()
    owner_one.login(owner_one_contact, owner_one_password)
    status, data, _ = owner_one.businesses()
    assert status == 200 and [item["id"] for item in data["businesses"]] == [business_one]
    assert data["businesses"][0]["displayName"] == business_names[business_one]
    assert owner_one.businesses({"role": "OWNER"})[0] == 400
    assert owner_one.businesses(extra_headers={"Origin": "https://foreign.invalid"})[0] == 403
    status, data, _ = owner_one.business(business_one, {
        "X-Person-Id": people["ownerTwo"], "X-Role": "OWNER",
        "Authorization": "Bearer forged-browser-token",
    })
    assert status == 200
    view = data["business"]
    assert view["membership"]["personId"] == people["ownerOne"]
    assert view["organizationId"] != business_one
    assert "accessToken" not in json.dumps(data) and "refreshToken" not in json.dumps(data)
    assert owner_one.business(business_one, {"Origin": "https://foreign.invalid"})[0] == 403
    assert owner_one.business(business_two)[0] == 404
    assert owner_one.business(business_one, extra_body={"personId": people["ownerTwo"], "role": "OWNER"})[0] == 400

    if os.environ.get("SMARTCORE_ARAZ11_ONLY") == "yes":
        assert os.environ.get("SMARTCORE_FINANCE_E2E") == "yes", "ARAZ-11 acceptance requires SMARTCORE_FINANCE_E2E=yes."
        def finance_error_code(body):
            if not isinstance(body, dict):
                return None
            nested = body.get("error")
            return body.get("code") or (nested.get("code") if isinstance(nested, dict) else None)

        def balance_of(party):
            status, data, _ = owner_one.request("/bff/finance/balances/read", {
                "businessId": business_one, "partyType": party["type"],
                "partyId": party["id"], "currency": "TOMAN",
            })
            assert status == 200, f"ARAZ-11 balance read failed ({status}, {data})."
            return data["result"]

        def ledger_of(party):
            status, data, _ = owner_one.request("/bff/finance/ledger/list", {
                "businessId": business_one, "partyType": party["type"], "partyId": party["id"], "limit": 100,
            })
            assert status == 200, f"ARAZ-11 ledger list failed ({status}, {data})."
            return data["result"]

        seller = {"type": "PERSON", "id": str(uuid.uuid4()), "displayName": "فروشندهٔ آزمون ARAZ-11"}
        owner_one.csrf()
        status, capability_result, _ = owner_one.request("/bff/business/capabilities", {
            "businessId": business_one, "capabilities": ["SERVICE", "COMMERCE"],
        }, {"Idempotency-Key": str(uuid.uuid4())})
        assert status == 200, f"ARAZ-11 capability setup failed ({status}, {capability_result})."
        item_code = "ARAZ11-ITEM-" + secrets.token_hex(4)
        status, created_item, _ = owner_one.request("/bff/business/catalog-items/create", {
            "businessId": business_one,
            "item": {
                "itemType": "GOLD", "code": item_code, "unit": "g",
                "quantityStep": "0.001", "karatLabel": "18", "finenessPerThousand": "750",
            },
        }, {"Idempotency-Key": str(uuid.uuid4())})
        assert status in (200, 201), f"ARAZ-11 catalog item setup failed ({status}, {created_item})."
        purchase_document = {
            "businessId": business_one,
            "documentType": "PURCHASE",
            "documentReference": "ARAZ11-PURCHASE-" + secrets.token_hex(4),
            "sourceOrigin": "TEST-ONLY ARAZ-11 local acceptance",
            "purchaseDate": datetime.now(timezone.utc).date().isoformat(),
            "itemCode": item_code,
            "referenceType": None,
            "referenceCode": None,
            "quantity": "1.000",
            "actualWeight": "1.000",
            "basis": {"type": "TOTAL_AMOUNT", "amount": "10000000"},
            "currency": "TOMAN",
            "owner": {"type": "BUSINESS", "id": business_one},
            "seller": seller,
        }
        status, created_document, _ = owner_one.request(
            "/bff/business/purchase-documents/create", purchase_document,
            {"Idempotency-Key": str(uuid.uuid4())},
        )
        assert status == 201, f"ARAZ-11 purchase document create failed ({status}, {created_document})."
        document = created_document["document"]
        document_id = document["documentId"]
        weight = document["actualWeight"]
        weight_value = weight.get("value") if isinstance(weight, dict) else weight
        assert document["seller"]["id"] == seller["id"] and weight_value == "1", (
            f"ARAZ-11 purchase document did not keep seller and actual weight: {created_document}."
        )
        print("ARAZ-11 PURCHASE DOCUMENT PASS: PURCHASE document with seller and actual weight created through BFF.")

        obligation_body = {
            "businessId": business_one,
            "source": {"type": "PURCHASE_DOCUMENT", "id": document_id},
            "obligationKind": "PURCHASE",
            "party": seller,
            "currency": "TOMAN",
            "amount": "10000000",
            "reason": "آزمون تعهد خرید ARAZ-11",
        }
        status, obligation_result, _ = owner_one.request(
            "/bff/finance/obligations/create", obligation_body,
            {"Idempotency-Key": str(uuid.uuid4())},
        )
        assert status in (200, 201), f"ARAZ-11 obligation create failed ({status}, {obligation_result})."
        obligation = obligation_result["result"]["obligation"]
        obligation_id = obligation["obligationId"]
        assert obligation["obligationKind"] == "PURCHASE" and obligation["direction"] == "PAYABLE", obligation
        assert obligation["source"] == {"type": "PURCHASE_DOCUMENT", "id": document_id}, obligation
        status, obligations_list, _ = owner_one.request("/bff/finance/obligations/list", {
            "businessId": business_one, "partyType": "PERSON", "partyId": seller["id"],
        })
        assert status == 200 and any(item["obligationId"] == obligation_id for item in obligations_list["result"]), (
            f"ARAZ-11 obligation list failed ({status}, {obligations_list})."
        )
        opening_balance = balance_of(seller)
        assert opening_balance["balance"] == "10000000" and opening_balance["balanceIrr"] == "100000000", opening_balance
        assert opening_balance["payable"] is True and opening_balance["settled"] is False, opening_balance
        print("ARAZ-11 OBLIGATION PASS: PURCHASE payable obligation for the purchase document increased the seller balance to 10,000,000 TOMAN.")

        def payment_body(amount, *, direction="OUTGOING", document=document_id, party=None, allocation_amount=None):
            return {
                "businessId": business_one,
                "source": {"type": "ARAZ11_ACCEPTANCE", "id": str(uuid.uuid4())},
                "direction": direction,
                "purchaseDocumentId": document,
                "party": party or seller,
                "currency": "TOMAN",
                "amount": amount,
                "allocations": [{"obligationId": obligation_id, "amount": allocation_amount or amount}],
                "reason": "آزمون پرداخت خرید ARAZ-11",
            }

        wrong_party = {"type": "PERSON", "id": str(uuid.uuid4()), "displayName": "فروشندهٔ نادرست ARAZ-11"}
        status, rejected_party, _ = owner_one.request(
            "/bff/finance/payments/create", payment_body("6000000", party=wrong_party),
            {"Idempotency-Key": str(uuid.uuid4())},
        )
        assert status == 409 and finance_error_code(rejected_party) == "PURCHASE_PAYMENT_PARTY_MISMATCH", (
            f"ARAZ-11 wrong-seller payment was not refused ({status}, {rejected_party})."
        )
        status, rejected_source, _ = owner_one.request(
            "/bff/finance/payments/create", payment_body("6000000", document=str(uuid.uuid4())),
            {"Idempotency-Key": str(uuid.uuid4())},
        )
        assert status == 409 and finance_error_code(rejected_source) == "PURCHASE_PAYMENT_SOURCE_MISMATCH", (
            f"ARAZ-11 wrong-document payment was not refused ({status}, {rejected_source})."
        )
        print("ARAZ-11 PAYMENT LINK GUARD PASS: wrong seller and wrong purchase document are refused with 409.")

        status, payment_result, _ = owner_one.request(
            "/bff/finance/payments/create", payment_body("6000000"),
            {"Idempotency-Key": str(uuid.uuid4())},
        )
        assert status in (200, 201), f"ARAZ-11 payment create failed ({status}, {payment_result})."
        payment = payment_result["result"]["payment"]
        payment_id = payment["paymentId"]
        assert payment["status"] == "SUBMITTED" and payment["purchaseDocumentId"] == document_id, payment
        status, read_payment, _ = owner_one.request("/bff/finance/payments/read", {
            "businessId": business_one, "paymentId": payment_id,
        })
        assert status == 200 and read_payment["result"]["status"] == "SUBMITTED", (
            f"ARAZ-11 payment read failed ({status}, {read_payment})."
        )
        assert balance_of(seller)["balance"] == "10000000", "Submitted payment must not change the balance."

        status, confirm_result, _ = owner_one.request("/bff/finance/payments/confirm", {
            "businessId": business_one, "paymentId": payment_id, "reason": "تأیید پرداخت آزمون ARAZ-11",
        }, {"Idempotency-Key": str(uuid.uuid4())})
        assert status in (200, 201) and confirm_result["result"]["payment"]["status"] == "CONFIRMED", (
            f"ARAZ-11 payment confirm failed ({status}, {confirm_result})."
        )
        settled_balance = balance_of(seller)
        assert settled_balance["balance"] == "4000000" and settled_balance["balanceIrr"] == "40000000", settled_balance
        ledger = ledger_of(seller)
        assert len(ledger) == 2 and {entry["entryKind"] for entry in ledger} == {"OBLIGATION", "PAYMENT"}, (
            f"ARAZ-11 ledger after confirm is unexpected: {ledger}."
        )
        status, payments_list, _ = owner_one.request("/bff/finance/payments/list", {
            "businessId": business_one, "partyType": "PERSON", "partyId": seller["id"],
        })
        assert status == 200 and any(item["paymentId"] == payment_id and item["status"] == "CONFIRMED"
                                    for item in payments_list["result"]), (
            f"ARAZ-11 payment list failed ({status}, {payments_list})."
        )
        print("ARAZ-11 PAYMENT CONFIRM PASS: OUTGOING payment stayed SUBMITTED without ledger effect, then confirm reduced the seller balance from 10,000,000 to 4,000,000 TOMAN.")

        status, rejected_result, _ = owner_one.request(
            "/bff/finance/payments/create", payment_body("1000000"),
            {"Idempotency-Key": str(uuid.uuid4())},
        )
        assert status in (200, 201), f"ARAZ-11 reject-path payment create failed ({status}, {rejected_result})."
        reject_payment_id = rejected_result["result"]["payment"]["paymentId"]
        status, reject_result, _ = owner_one.request("/bff/finance/payments/reject", {
            "businessId": business_one, "paymentId": reject_payment_id, "reason": "رد پرداخت آزمون ARAZ-11",
        }, {"Idempotency-Key": str(uuid.uuid4())})
        assert status in (200, 201) and reject_result["result"]["payment"]["status"] == "REJECTED", (
            f"ARAZ-11 payment reject failed ({status}, {reject_result})."
        )
        assert balance_of(seller)["balance"] == "4000000", "Rejected payment must not change the balance."
        assert len(ledger_of(seller)) == 2, "Rejected payment must not add ledger entries."
        print("ARAZ-11 PAYMENT REJECT PASS: rejected payment left the 4,000,000 TOMAN balance and the ledger unchanged.")
        print("ARAZ-11 LIVE BFF-TO-FINANCE PASS: purchase document, obligation, party balance, payment link guards, submit/confirm/reject, payment list and ledger all passed through BFF and Finance.")
        return {"businessIds": [business_one, business_two], "personIds": people}

    owner_two = Browser()
    owner_two.login(owner_two_contact, owner_two_password)
    status, data, _ = owner_two.businesses()
    assert status == 200 and [item["id"] for item in data["businesses"]] == [business_two]
    status, data, _ = owner_two.business(business_two)
    owner_two_actor_matches_fixture = (
        status == 200
        and data["business"]["membership"]["personId"] == people["ownerTwo"]
    )
    assert status == 200 and data["business"]["organizationId"] != business_two \
        and owner_two_actor_matches_fixture
    assert owner_two.business(business_one)[0] == 404
    assert owner_one.business(business_two)[0] == 404

    customer = Browser()
    customer.login(customer_email, customer_password)
    status, data, _ = customer.businesses()
    assert status == 200 and [item["id"] for item in data["businesses"]] == [business_one]
    status, data, _ = customer.business(business_one)
    assert status == 200
    assert data["business"]["membership"]["personId"] == people["customer"]
    assert "organizationId" not in data["business"]
    assert customer.business(business_two)[0] == 404
    assert customer.business(business_one, extra_body={"role": "OWNER"})[0] == 400

    pending_access = Browser()
    pending_access.login(pending_access_contact, pending_access_password)

    introductions_path = "/bff/business/customers/introductions"
    introductions_body = {"businessId": business_one}
    anonymous.csrf()
    anonymous_status, anonymous_result, _ = anonymous.request(introductions_path, introductions_body)
    assert anonymous_status == 401, (
        f"Unauthenticated introductions request returned {anonymous_status} ({anonymous_result})."
    )
    invalid_introducer = Browser()
    invalid_introducer.cookies["__Host-smartcore-session"] = "A" * 64
    invalid_introducer.csrf()
    invalid_status, invalid_result, _ = invalid_introducer.request(
        introductions_path, introductions_body,
    )
    assert invalid_status == 401, (
        f"Invalid-session introductions request returned {invalid_status} ({invalid_result})."
    )
    assert customer.request(
        introductions_path, introductions_body, {"X-CSRF-Token": ""},
    )[0] == 403
    assert customer.request(
        introductions_path, introductions_body, {"Origin": "https://foreign.invalid"},
    )[0] == 403
    status, foreign_role_introductions, _ = owner_two.request(
        introductions_path, introductions_body,
    )
    assert status == 200 and foreign_role_introductions == {
        "customerPersonIds": [],
        "customers": [],
        "canManageInvitationPermissions": False,
    }, "A non-introducer must not see introductions or permission management."
    status, foreign_business_introductions, _ = customer.request(
        introductions_path, {"businessId": business_two},
    )
    assert status == 200 and foreign_business_introductions == {
        "customerPersonIds": [],
        "customers": [],
        "canManageInvitationPermissions": False,
    }, "A cross-Business introductions read must not expose another Business's customer data."

    invitation_permission = {
        "businessId": business_one,
        "customerPersonId": people["customer"],
        "enabled": True,
    }
    unauthorized_customer_issue = {
        "businessId": business_one,
        "purpose": "CUSTOMER",
        "recipientPersonId": people["ownerTwo"],
        "expiresAt": (datetime.now(timezone.utc) + timedelta(days=1))
            .replace(microsecond=0).isoformat(),
    }
    assert customer.request(
        "/bff/business/invitations/issue", unauthorized_customer_issue,
    )[0] == 404, "An active customer without the owner's grant cannot issue invitations"
    status, data, _ = owner_one.request(
        "/bff/business/customer-invitation-permission", invitation_permission,
    )
    assert status == 200 and data == {"status": "granted", "idempotent": False}, (
        "Owner invitation-permission grant failed: "
        f"HTTP {status}, body status={data.get('status') if isinstance(data, dict) else 'unknown'}, "
        f"error={data.get('code') or (data.get('error', {}).get('code') if isinstance(data.get('error'), dict) else 'none') if isinstance(data, dict) else 'none'}, "
        f"idempotent={data.get('idempotent') if isinstance(data, dict) else 'unknown'}"
    )
    status, data, _ = owner_one.request(
        "/bff/business/customer-invitation-permission", invitation_permission,
    )
    assert status == 200 and data == {"status": "granted", "idempotent": True}
    assert customer.request(
        "/bff/business/customer-invitation-permission",
        {**invitation_permission, "enabled": False},
    )[0] == 400, "The customer cannot grant or revoke their own invitation permission"
    assert owner_two.request(
        "/bff/business/customer-invitation-permission", invitation_permission,
    )[0] == 404, "A foreign Business owner cannot grant a permission in this Business"
    assert owner_one.request(
        "/bff/business/customer-invitation-permission",
        {**invitation_permission, "customerPersonId": str(uuid.uuid4())},
    )[0] == 404, "An arbitrary Person cannot receive an invitation permission"

    delegated_invitation_contact = "+989" + f"{secrets.randbelow(1_000_000_000):09d}"
    delegated_issue = {
        "businessId": business_one,
        "purpose": "CUSTOMER",
        "recipientProofMethod": "VerifiedMobile",
        "recipientContact": delegated_invitation_contact,
        "expiresAt": (datetime.now(timezone.utc) + timedelta(days=1))
            .replace(microsecond=0).isoformat(),
    }
    status, delegated_result, _ = customer.request(
        "/bff/business/invitations/issue", delegated_issue,
    )
    delegated_error = delegated_result.get("error", {}).get("code") \
        if isinstance(delegated_result, dict) and isinstance(delegated_result.get("error"), dict) \
        else "none"
    assert status == 201 and re.fullmatch(r"[A-Za-z0-9_-]{43}", delegated_result.get("token", "")), (
        f"Delegated CUSTOMER invitation issue failed: HTTP {status}, error={delegated_error}"
    )
    status, revoked_result, _ = customer.request(
        "/bff/business/invitations/revoke",
        {"businessId": business_one, "invitationId": delegated_result["invitationId"]},
    )
    assert status == 200 and revoked_result["status"] == "revoked"

    delegated_person_issue = {
        "businessId": business_one,
        "purpose": "CUSTOMER",
        "recipientPersonId": people["ownerTwo"],
        "expiresAt": (datetime.now(timezone.utc) + timedelta(days=1))
            .replace(microsecond=0).isoformat(),
    }
    status, delegated_person_result, _ = customer.request(
        "/bff/business/invitations/issue", delegated_person_issue,
    )
    assert status == 201 and re.fullmatch(r"[A-Za-z0-9_-]{43}", delegated_person_result["token"])
    status, accepted_result, _ = owner_two.request(
        "/bff/business/invitations/accept", {"token": delegated_person_result["token"]},
    )
    assert status == 200 and accepted_result == {
        "status": "accepted",
        "idempotent": False,
        "businessId": business_one,
    }
    introduced_relationship = business_fixture(
        "customer-relationship",
        adminConnection=admin_connection,
        businessId=business_one,
        personId=people["ownerTwo"],
    )
    inviter_matches_fixture = (
        introduced_relationship is not None
        and introduced_relationship["introducerPersonId"] == people["customer"]
    )
    invitee_matches_fixture = (
        introduced_relationship is not None
        and introduced_relationship["sourceInvitationId"] == delegated_person_result["invitationId"]
    )
    assert introduced_relationship == {
        "status": "PendingApproval",
        "introducerPersonId": people["customer"],
        "sourceInvitationId": delegated_person_result["invitationId"],
    }
    status, introduced_data, _ = customer.request(introductions_path, introductions_body)
    introduced_error = "none"
    if isinstance(introduced_data, dict):
        nested_error = introduced_data.get("error")
        introduced_error = nested_error.get("code", "none") \
            if isinstance(nested_error, dict) else introduced_data.get("code", "none")
    assert status == 200 and introduced_data.get("canManageInvitationPermissions") is False, (
        "Introducer details were unavailable or exposed permission management: "
        f"HTTP {status}, error={introduced_error}, "
        f"canManageInvitationPermissions={introduced_data.get('canManageInvitationPermissions') if isinstance(introduced_data, dict) else 'unknown'}"
    )
    delegated_customer = next(
        item for item in introduced_data["customers"]
        if item["personId"] == people["ownerTwo"]
    )
    assert delegated_customer["relationshipStatus"] == "PendingApproval"
    assert delegated_customer["verifiedMobile"] == owner_two_contact
    if os.environ.get("SMARTCORE_BUSINESS_INTRODUCTIONS_ONLY") == "yes":
        approval_status, approval_result, _ = customer.request(
            "/bff/business/customers/introducer-approval",
            {"businessId": business_one, "customerPersonId": people["ownerTwo"]},
        )
        assert approval_status == 503 and approval_result.get("code") == "BFF_UNAVAILABLE", (
            "Introducer approval must remain disabled without durable Growth delivery."
        )
        status, introductions_after_denial, _ = customer.request(
            introductions_path, introductions_body,
        )
        assert status == 200 and any(
            item["personId"] == people["ownerTwo"]
            and item["relationshipStatus"] == "PendingApproval"
            for item in introductions_after_denial["customers"]
        ), "A denied approval request must not activate the introduced relationship."
        print("B1 customer-introductions target PASS: authorized pending details are readable without Growth; approval is unavailable and leaves the relationship pending.")
        return
    approval_enabled = os.environ.get("SMARTCORE_GROWTH_REFERRAL_E2E") == "yes"
    if not approval_enabled:
        # Without durable Growth delivery the BFF keeps introducer approval off. Do not
        # turn that 503 into a pass: assert the refusal and that the relationship stays
        # PendingApproval, and say the 409 self-approval contract was not exercised.
        disabled_status, disabled_result, _ = customer.request(
            "/bff/business/customers/introducer-approval",
            {"businessId": business_one, "customerPersonId": people["ownerTwo"]},
        )
        assert disabled_status == 503 and disabled_result.get("code") == "BFF_UNAVAILABLE", (
            "Introducer approval must stay disabled without durable Growth delivery: "
            f"HTTP {disabled_status}, body={disabled_result}"
        )
        status, still_pending, _ = customer.request(introductions_path, introductions_body)
        assert status == 200 and any(
            item["personId"] == people["ownerTwo"]
            and item["relationshipStatus"] == "PendingApproval"
            for item in still_pending["customers"]
        ), "A disabled approval route must not activate the introduced relationship."
        print("B1 introducer-approval: Growth is off, so approval is refused with 503 BFF_UNAVAILABLE and the relationship stays PendingApproval; the 409 self-approval contract was not exercised in this run.")
    else:
        self_approval_status, self_approval_result, _ = owner_two.request(
            "/bff/business/customers/introducer-approval",
            {"businessId": business_one, "customerPersonId": people["ownerTwo"]},
        )
        self_approval_error = "none"
        if isinstance(self_approval_result, dict):
            nested_error = self_approval_result.get("error")
            self_approval_error = nested_error.get("code", "none")                 if isinstance(nested_error, dict) else self_approval_result.get("code", "none")
        assert self_approval_status == 409 and self_approval_error == "RELATIONSHIP_NOT_APPROVABLE", (
            "Self-approval rejection mismatch: "
            f"HTTP {self_approval_status}, error={self_approval_error}, "
            f"actorMatchesInvitee={owner_two_actor_matches_fixture}, "
            f"inviterMatchesCustomer={inviter_matches_fixture}, "
            f"inviteeAndInvitationMatch={invitee_matches_fixture}"
        )
        status, approval_result, _ = customer.request(
            "/bff/business/customers/introducer-approval",
            {"businessId": business_one, "customerPersonId": people["ownerTwo"]},
        )
        assert status == 200 and approval_result == {"status": "approved", "idempotent": False}
        status, refreshed_introductions, _ = customer.request(introductions_path, introductions_body)
        assert status == 200 and any(
            item["personId"] == people["ownerTwo"] and item["relationshipStatus"] == "Active"
            for item in refreshed_introductions["customers"]
        )

    # B04 needs a customer that stays PendingApproval even after Growth approval.
    # ownerTwo becomes Active, so introduce a separate Person here.
    pending_invitation = {
        "businessId": business_one,
        "purpose": "CUSTOMER",
        "recipientPersonId": people["pendingAccess"],
        "expiresAt": (datetime.now(timezone.utc) + timedelta(days=1))
            .replace(microsecond=0).isoformat(),
    }
    status, pending_issue, _ = customer.request(
        "/bff/business/invitations/issue", pending_invitation,
    )
    assert status == 201 and isinstance(pending_issue.get("token"), str), (
        f"Pending-access invitation issue failed: {status} {pending_issue}."
    )
    status, pending_accept, _ = pending_access.request(
        "/bff/business/invitations/accept", {"token": pending_issue["token"]},
    )
    assert status == 200 and pending_accept.get("status") == "accepted", (
        f"Pending-access invitation acceptance failed: {status} {pending_accept}."
    )
    pending_relationship = business_fixture(
        "customer-relationship",
        adminConnection=admin_connection,
        businessId=business_one,
        personId=people["pendingAccess"],
    )
    assert pending_relationship is not None and pending_relationship["status"] == "PendingApproval", (
        f"A delegated introduction must stay PendingApproval: {pending_relationship}."
    )

    revoked_permission = {**invitation_permission, "enabled": False}
    assert owner_one.request(
        "/bff/business/customer-invitation-permission", revoked_permission,
    )[0] == 200
    status, data, _ = owner_one.request(
        "/bff/business/customer-invitation-permission", revoked_permission,
    )
    assert status == 200 and data == {"status": "revoked", "idempotent": True}
    blocked_issue = {
        **delegated_issue,
        "recipientContact": "+989" + f"{secrets.randbelow(1_000_000_000):09d}",
    }
    assert customer.request("/bff/business/invitations/issue", blocked_issue)[0] == 404, (
        "Server-side revocation must immediately prevent further delegated invitation issuance"
    )
    permission_audit = business_fixture(
        "customer-invitation-permission-audit",
        adminConnection=admin_connection,
        businessId=business_one,
        personId=people["customer"],
    )
    assert sorted(row["eventType"] for row in permission_audit) == ["Granted", "Revoked"]
    assert all(row["actorPersonId"] == people["ownerOne"] for row in permission_audit)
    print("B02 INVITATION PERMISSION PASS: owner grant/revoke is idempotent and audited; only an active same-Business customer can issue while enabled; cross-Business, self-management, arbitrary Person, and post-revocation issuance are rejected.")

    if inventory_e2e:
        def registration_body(target_business, reference_id, unit="g", step="0.001"):
            return {
                "businessId": target_business,
                "item": {
                    "externalItemType": "PRODUCT",
                    "externalItemId": reference_id,
                    "unit": unit,
                    "quantityStep": step,
                },
            }

        def assert_rejected_without_inventory_change(
            browser, route, body, expected_status, expected_code, idempotency_key=None,
        ):
            before = inventory_state(business_one)
            browser.csrf()
            status, data, _ = browser.request(route, body, {
                "Idempotency-Key": idempotency_key or secrets.token_urlsafe(24),
            })
            response_code = data.get("error", {}).get("code") if isinstance(data, dict) else None
            response_code = response_code or (data.get("code") if isinstance(data, dict) else None)
            assert status == expected_status and response_code == expected_code, (
                f"Inventory rejection returned {status} ({data})."
            )
            after = inventory_state(business_one)
            assert after["counts"] == before["counts"], "A rejected Inventory request changed PostgreSQL."

        inventory_route = "/bff/inventory/items/register"
        assert_rejected_without_inventory_change(
            anonymous, inventory_route, registration_body(business_one, inventory_reference_id),
            401, "REAUTHENTICATION_REQUIRED",
        )
        assert_rejected_without_inventory_change(
            customer, inventory_route, registration_body(business_one, inventory_reference_id),
            403, "FORBIDDEN",
        )
        assert_rejected_without_inventory_change(
            owner_two, inventory_route, registration_body(business_one, inventory_reference_id),
            403, "FORBIDDEN",
        )
        assert_rejected_without_inventory_change(
            owner_one, inventory_route, registration_body(business_two, inventory_reference_id),
            403, "FORBIDDEN",
        )
        assert_rejected_without_inventory_change(
            owner_one, inventory_route, registration_body(business_one, str(uuid.uuid4())),
            404, "NOT_FOUND",
        )
        assert_rejected_without_inventory_change(
            owner_one, inventory_route, registration_body(business_one, foreign_inventory_reference_id),
            404, "NOT_FOUND",
        )
        assert_rejected_without_inventory_change(
            owner_one, inventory_route, registration_body(business_one, inventory_reference_id, "piece", "1"),
            409, "ITEM_REFERENCE_MISMATCH",
        )
        forged_actor = {
            **registration_body(business_one, inventory_reference_id),
            "actorPersonId": people["ownerTwo"],
            "role": "OWNER",
            "permission": "inventory.manage",
        }
        assert_rejected_without_inventory_change(
            owner_one, inventory_route, forged_actor, 400, "VALIDATION_FAILED",
        )

        registration_key = secrets.token_urlsafe(24)
        registration = registration_body(business_one, inventory_reference_id)
        status, created, _ = owner_one.request(
            inventory_route, registration, {"Idempotency-Key": registration_key},
        )
        assert status == 201 and created["result"]["replayed"] is False
        item_id = created["result"]["item"]["itemId"]
        status, replayed, _ = owner_one.request(
            inventory_route, registration, {"Idempotency-Key": registration_key},
        )
        assert status == 201 and replayed["result"]["replayed"] is True
        assert replayed["result"]["item"]["itemId"] == item_id

        inactive_person_owner_event = {
            "businessId": business_one,
            "itemId": item_id,
            "event": {
                "kind": "OWNER_ASSIGNMENT",
                "quantity": "0.001",
                "reason": "TEST-ONLY inactive person owner reference rejection",
                "reference": {"type": "TEST_OPERATION", "id": str(uuid.uuid4())},
                "owner": {"type": "PERSON", "id": people["invitationRejection"]},
            },
        }
        assert_rejected_without_inventory_change(
            owner_one, "/bff/inventory/events/record", inactive_person_owner_event,
            403, "FORBIDDEN",
        )
        foreign_business_owner_event = {
            "businessId": business_one,
            "itemId": item_id,
            "event": {
                "kind": "OWNER_ASSIGNMENT",
                "quantity": "0.001",
                "reason": "TEST-ONLY cross-business business owner reference rejection",
                "reference": {"type": "TEST_OPERATION", "id": str(uuid.uuid4())},
                "owner": {"type": "BUSINESS", "id": business_two},
            },
        }
        assert_rejected_without_inventory_change(
            owner_one, "/bff/inventory/events/record", foreign_business_owner_event,
            403, "FORBIDDEN",
        )

        receipt = {
            "businessId": business_one,
            "itemId": item_id,
            "event": {
                "kind": "PHYSICAL_RECEIPT",
                "quantity": "0.010",
                "reason": "TEST-ONLY isolated owner inventory receipt",
                "reference": {"type": "TEST_RECEIPT", "id": str(uuid.uuid4())},
            },
        }
        receipt_key = secrets.token_urlsafe(24)
        status, recorded, _ = owner_one.request(
            "/bff/inventory/events/record", receipt, {"Idempotency-Key": receipt_key},
        )
        assert status == 200 and recorded["result"]["replayed"] is False
        first_event_id = recorded["result"]["event"]["eventId"]
        status, replayed_event, _ = owner_one.request(
            "/bff/inventory/events/record", receipt, {"Idempotency-Key": receipt_key},
        )
        assert status == 200 and replayed_event["result"]["replayed"] is True
        assert replayed_event["result"]["event"]["eventId"] == first_event_id

        customer_owner_assignment = {
            "businessId": business_one,
            "itemId": item_id,
            "event": {
                "kind": "OWNER_ASSIGNMENT",
                "quantity": "0.010",
                "reason": "TEST-ONLY assignment to an active same-Business customer",
                "reference": {"type": "TEST_OPERATION", "id": str(uuid.uuid4())},
                "owner": {"type": "PERSON", "id": people["ownerTwo"]},
            },
        }
        owner_assignment_key = secrets.token_urlsafe(24)
        status, assigned, _ = owner_one.request(
            "/bff/inventory/events/record", customer_owner_assignment,
            {"Idempotency-Key": owner_assignment_key},
        )
        assert status == 200 and assigned["result"]["replayed"] is False
        assert assigned["result"]["event"]["owner"] == customer_owner_assignment["event"]["owner"]
        assigned_event_id = assigned["result"]["event"]["eventId"]
        status, assignment_replay, _ = owner_one.request(
            "/bff/inventory/events/record", customer_owner_assignment,
            {"Idempotency-Key": owner_assignment_key},
        )
        assert status == 200 and assignment_replay["result"]["replayed"] is True
        assert assignment_replay["result"]["event"]["eventId"] == assigned_event_id

        concurrent_receipt = {
            **receipt,
            "event": {
                **receipt["event"],
                "quantity": "0.020",
                "reference": {"type": "TEST_RECEIPT", "id": str(uuid.uuid4())},
            },
        }
        concurrent_key = secrets.token_urlsafe(24)
        with concurrent.futures.ThreadPoolExecutor(max_workers=2) as pool:
            results = list(pool.map(
                lambda _: owner_one.request("/bff/inventory/events/record", concurrent_receipt,
                                            {"Idempotency-Key": concurrent_key}),
                range(2),
            ))
        assert [result[0] for result in results] == [200, 200]
        concurrent_results = [result[1]["result"] for result in results]
        assert len({result["event"]["eventId"] for result in concurrent_results}) == 1
        assert sorted(result["replayed"] for result in concurrent_results) == [False, True]

        changed_receipt = {
            **receipt,
            "event": {**receipt["event"], "quantity": "0.011"},
        }
        assert_rejected_without_inventory_change(
            owner_one, "/bff/inventory/events/record", changed_receipt,
            409, "IDEMPOTENCY_CONFLICT", idempotency_key=receipt_key,
        )

        business_fixture(
            "owner-status", businessId=business_one, personId=people["ownerOne"], status="Suspended",
        )
        assert_rejected_without_inventory_change(
            owner_one, inventory_route, registration_body(business_one, inventory_reference_id),
            403, "FORBIDDEN",
        )
        business_fixture(
            "owner-status", businessId=business_one, personId=people["ownerOne"], status="Active",
        )

        inspected = inventory_state(business_one, item_id)
        assert inspected["item"]["event_count"] == 3
        assert inspected["item"]["physical_units"] == "30000"
        assert inspected["item"]["owned_units"] == "10000"
        assert inspected["counts"] == {"items": 1, "events": 3, "idempotency": 4, "effects": 3}
        print("BFF INVENTORY HTTP PASS: live owner-only Identity->Business->Commerce->Inventory->PostgreSQL writes; inactive Person and foreign Business owner assignments are rejected without DB effects; an active same-Business customer may own stock without becoming a Business owner; exact readback, replay conflict, concurrent retry once, and tenant isolation verified.")

    araz_browser = subprocess.run(
        ["node", str(araz_root / "e2e/owner-flow.mjs")],
        input=json.dumps({
            "origin": origin,
            "mobile": owner_one_contact,
            "password": owner_one_password,
            "businessId": business_one,
            "businessName": business_names[business_one],
            "otherBusinessId": business_two,
            "personId": people["ownerOne"],
        }),
        text=True, encoding="utf-8", errors="replace", capture_output=True, timeout=300,
        env=child_environment({
            "SMARTCORE_BROWSER_EXECUTABLE": os.environ["SMARTCORE_BROWSER_EXECUTABLE"],
        } if os.environ.get("SMARTCORE_BROWSER_EXECUTABLE") else {}),
    )
    assert araz_browser.returncode == 0, (
        f"Araz Chromium acceptance failed ({araz_browser.stderr[-4000:].strip() or 'no diagnostic'})."
    )
    print(araz_browser.stdout.strip())
    catalog_proof_line = next(
        (line.removeprefix("P01_COMMERCE_CATALOG_PROOF ")
         for line in araz_browser.stdout.splitlines()
         if line.startswith("P01_COMMERCE_CATALOG_PROOF ")),
        None,
    )
    if inventory_e2e:
        assert catalog_proof_line is not None, "Araz Chromium did not emit catalog proof."
        catalog_proof = json.loads(catalog_proof_line)
        capability_root = root.parent / "SmartCoreBusinessCapability"
        postgres_check = subprocess.run(
            ["node", str(capability_root / "scripts/assertBrowserCatalogProof.js")],
            input=json.dumps({
                "adminConnection": os.environ["SMARTCORE_COMMERCE_TEST_ADMIN_DATABASE_URL"],
                "inventoryAdminConnection": os.environ["SMARTCORE_INVENTORY_TEST_ADMIN_DATABASE_URL"],
                "proof": catalog_proof,
                "ownerPersonId": people["ownerOne"],
            }),
            text=True,
            encoding="utf-8",
            errors="replace",
            capture_output=True,
            timeout=30,
            cwd=capability_root,
            env=child_environment(),
        )
        assert postgres_check.returncode == 0, (
            f"Chromium catalog PostgreSQL verification failed ({postgres_check.stderr.strip() or 'no diagnostic'})."
        )
        print(postgres_check.stdout.strip())
        catalog_path = "/bff/business/catalog-items/create"
        catalog_read_path = "/bff/business/catalog-items/read"
        catalog_item = {
            "itemType": "GOLD",
            "code": "TEST-DENIED-CATALOG",
            "unit": "g",
            "quantityStep": "0.001",
            "karatLabel": "18",
            "finenessPerThousand": "750",
        }

        def catalog_create(browser, target_business, item=catalog_item, headers=None):
            browser.csrf()
            return browser.request(catalog_path, {
                "businessId": target_business,
                "item": item,
            }, {
                "Idempotency-Key": str(uuid.uuid4()),
                **(headers or {}),
            })

        status, data, _ = catalog_create(anonymous, business_one)
        assert status == 401 and data == {"code": "REAUTHENTICATION_REQUIRED"}, (
            f"Catalog create accepted an anonymous session ({status}, {data})."
        )
        catalog_invalid = Browser()
        catalog_invalid.csrf()
        catalog_invalid.cookies["__Host-smartcore-session"] = "A" * 64
        status, data, _ = catalog_invalid.request(catalog_path, {
            "businessId": business_one,
            "item": catalog_item,
        }, {"Idempotency-Key": str(uuid.uuid4())})
        assert status == 401 and data == {"code": "REAUTHENTICATION_REQUIRED"}, (
            f"Catalog create accepted an invalid session ({status}, {data})."
        )
        for browser in (customer, owner_two):
            status, data, _ = catalog_create(browser, business_one)
            assert status == 403 and data == {"code": "FORBIDDEN"}, (
                f"Catalog create accepted a non-owner ({status}, {data})."
            )
        status, data, _ = catalog_create(owner_one, business_two)
        assert status == 403 and data == {"code": "FORBIDDEN"}, (
            f"Catalog create crossed a Business boundary ({status}, {data})."
        )
        status, data, _ = owner_one.request(catalog_read_path, {
            "businessId": business_two,
            "itemId": str(uuid.uuid4()),
        })
        assert status == 403 and data == {"code": "FORBIDDEN"}, (
            f"Catalog read crossed a Business boundary ({status}, {data})."
        )
        status, data, _ = customer.request(catalog_read_path, {
            "businessId": business_one,
            "itemId": str(uuid.uuid4()),
        })
        assert status == 403 and data == {"code": "FORBIDDEN"}, (
            f"Catalog read accepted a non-owner ({status}, {data})."
        )
        status, data, _ = catalog_create(
            owner_one, business_one, headers={"X-CSRF-Token": ""},
        )
        assert status == 403 and data == {"code": "CSRF_REJECTED"}
        status, data, _ = catalog_create(
            owner_one, business_one, headers={"Origin": "https://foreign.invalid"},
        )
        assert status == 403 and data == {"code": "ORIGIN_REJECTED"}
        status, data, _ = catalog_create(
            owner_one, business_one,
            item={**catalog_item, "actorPersonId": people["ownerTwo"]},
        )
        assert status == 400 and data == {"code": "VALIDATION_FAILED"}
    # B04: customer administration and trade access through the BFF (this slice).
    customers_list = "/bff/business/customers/list"
    customers_detail = "/bff/business/customers/detail"
    trade_access = "/bff/business/customers/trade-access"
    status, listed, _ = owner_one.request(customers_list, {"businessId": business_one})
    assert status == 200 and isinstance(listed.get("customers"), list), (
        f"B04 customer list failed ({status}, {listed})."
    )
    assert people["customer"] in {item["personId"] for item in listed["customers"]}
    assert all(item["tradeAccess"]["state"] in ("ACTIVE", "SUSPENDED") for item in listed["customers"])
    status, detail, _ = owner_one.request(
        customers_detail, {"businessId": business_one, "personId": people["customer"]},
    )
    assert status == 200 and detail["customer"]["personId"] == people["customer"], (
        f"B04 detail failed ({status}, {detail})."
    )
    assert detail["customer"]["tradeAccess"]["state"] == "ACTIVE"
    assert isinstance(detail["introducerHistory"], list) and isinstance(detail["tradeAccessHistory"], list)
    suspend_body = {
        "businessId": business_one, "personId": people["customer"], "action": "SUSPEND",
        "reasonCode": "OWNER_DECISION", "reasonText": "TEST-ONLY trade access suspension",
        "requestId": str(uuid.uuid4()),
    }
    status, suspended, _ = owner_one.request(trade_access, suspend_body)
    assert status == 200 and suspended["changed"] is True and suspended["replayed"] is False, (
        f"B04 suspension failed ({status}, {suspended})."
    )
    assert suspended["customer"]["tradeAccess"]["state"] == "SUSPENDED"
    status, replay, _ = owner_one.request(trade_access, suspend_body)
    assert status == 200 and replay["replayed"] is True and replay["changed"] is False, (
        f"B04 replay failed ({status}, {replay})."
    )
    status, conflict, _ = owner_one.request(trade_access, {**suspend_body, "action": "RESUME"})
    assert status == 409, f"B04 idempotency conflict returned {status} ({conflict})."
    status, resumed, _ = owner_one.request(
        trade_access, {**suspend_body, "action": "RESUME", "requestId": str(uuid.uuid4())},
    )
    assert status == 200 and resumed["customer"]["tradeAccess"]["state"] == "ACTIVE"
    # Returning trade access must never approve a PendingApproval relationship.
    for pending_action in ("SUSPEND", "RESUME"):
        status, pending_mutation, _ = owner_one.request(trade_access, {
            "businessId": business_one, "personId": people["pendingAccess"], "action": pending_action,
            "reasonCode": "OWNER_DECISION", "reasonText": "TEST-ONLY pending access change",
            "requestId": str(uuid.uuid4()),
        })
        assert status == 200, f"B04 {pending_action} on a pending customer failed ({status}, {pending_mutation})."
    status, pending_detail, _ = owner_one.request(
        customers_detail, {"businessId": business_one, "personId": people["pendingAccess"]},
    )
    assert status == 200 and pending_detail["customer"]["relationshipStatus"] == "PendingApproval", (
        "Returning trade access must not bypass PendingApproval: "
        f"{status} {pending_detail.get('customer', {}).get('relationshipStatus')}"
    )
    assert customer.request(customers_list, {"businessId": business_one})[0] == 403
    assert owner_one.request(customers_list, {"businessId": business_two})[0] == 403, (
        "B04 customer list crossed a Business boundary"
    )
    assert owner_one.request(customers_detail, {"businessId": business_two, "personId": people["customer"]})[0] == 403
    status, invalid_action, _ = owner_one.request(trade_access, {**suspend_body, "action": "GRANT"})
    assert status == 400 and invalid_action == {"code": "VALIDATION_FAILED"}
    status, forged, _ = owner_one.request(trade_access, {**suspend_body, "actorPersonId": people["ownerTwo"]})
    assert status == 400 and forged == {"code": "VALIDATION_FAILED"}
    anonymous.csrf()
    assert anonymous.request(customers_list, {"businessId": business_one})[0] == 401
    status, csrf_rejected, _ = owner_one.request(
        customers_list, {"businessId": business_one}, {"X-CSRF-Token": ""},
    )
    assert status == 403 and csrf_rejected == {"code": "CSRF_REJECTED"}
    status, origin_rejected, _ = owner_one.request(
        customers_list, {"businessId": business_one}, {"Origin": "https://foreign.invalid"},
    )
    assert status == 403 and origin_rejected == {"code": "ORIGIN_REJECTED"}
    print("B04 CUSTOMER ADMIN PASS: list, detail, suspend/resume with replay and 409 conflict, PendingApproval cannot be bypassed by returning access, non-owner and cross-Business are refused, and session/CSRF/Origin/actor tampering are rejected.")

    if inventory_e2e and os.environ.get("SMARTCORE_PURCHASE_DOCUMENT_E2E") == "yes":
        # K03: OPENING and PURCHASE documents through the BFF on the canonical catalog.
        document_code = "TEST-K03-ITEM"
        owner_one.csrf()
        status, created_item, _ = owner_one.request("/bff/business/catalog-items/create", {
            "businessId": business_one,
            "item": {
                "itemType": "GOLD", "code": document_code, "unit": "g",
                "quantityStep": "0.001", "karatLabel": "18", "finenessPerThousand": "750",
            },
        }, {"Idempotency-Key": str(uuid.uuid4())})
        assert status in (200, 201), f"K03 catalog item setup failed ({status}, {created_item})."
        purchase_document = {
            "businessId": business_one,
            "documentType": "OPENING",
            "documentReference": "TEST-OPENING-0001",
            "sourceOrigin": "TEST-ONLY local acceptance",
            "purchaseDate": datetime.now(timezone.utc).date().isoformat(),
            "itemCode": document_code,
            "referenceType": None,
            "referenceCode": None,
            "quantity": "1.000",
            "basis": {"type": "TOTAL_AMOUNT", "amount": "10000000"},
            "currency": "TOMAN",
            "owner": {"type": "BUSINESS", "id": business_one},
            "seller": None,
            "actualWeight": "1.000",
        }
        document_path = "/bff/business/purchase-documents/create"
        document_key = str(uuid.uuid4())
        owner_one.csrf()
        status, opening, _ = owner_one.request(document_path, purchase_document, {"Idempotency-Key": document_key})
        assert status == 201 and opening.get("replayed") is False, f"K03 OPENING create failed ({status}, {opening})."
        document_id = opening["document"]["documentId"]
        status, replay, _ = owner_one.request(document_path, purchase_document, {"Idempotency-Key": document_key})
        assert status == 200 and replay.get("replayed") is True, f"K03 replay failed ({status}, {replay})."
        status, conflict, _ = owner_one.request(
            document_path,
            {**purchase_document, "currency": "IRR", "basis": {"type": "TOTAL_AMOUNT", "amount": "9"}},
            {"Idempotency-Key": document_key},
        )
        assert status == 409, f"K03 idempotency conflict returned {status} ({conflict})."
        purchase = {
            **purchase_document, "documentType": "PURCHASE", "documentReference": "TEST-PURCHASE-0001",
            "currency": "IRR", "basis": {"type": "UNIT_PRICE", "amount": "7500000"}, "quantity": "2.500",
            "actualWeight": "2.500",
            "seller": {"type": "PERSON", "id": str(uuid.uuid4()), "displayName": "فروشندهٔ آزمون K03"},
        }
        status, purchased, _ = owner_one.request(document_path, purchase, {"Idempotency-Key": str(uuid.uuid4())})
        assert status == 201, f"K03 PURCHASE create failed ({status}, {purchased})."
        status, documents, _ = owner_one.request(
            "/bff/business/purchase-documents/list", {"businessId": business_one},
        )
        assert status == 200 and document_id in {item["documentId"] for item in documents["documents"]}, (
            f"K03 list failed ({status}, {documents})."
        )
        status, read, _ = owner_one.request(
            "/bff/business/purchase-documents/read", {"businessId": business_one, "documentId": document_id},
        )
        assert status == 200 and read["document"]["documentId"] == document_id
        documents_before_restart = sorted(
            item["documentId"] for item in documents["documents"])
        # A real Commerce host restart, not a reconnect: the same document must read back.
        business_control["commerce_stop"]()
        try:
            outage = owner_one.request(
                "/bff/business/purchase-documents/read",
                {"businessId": business_one, "documentId": document_id},
            )[0]
            assert outage == 503, f"Commerce outage returned {outage} instead of 503."
        finally:
            business_control["commerce_start"]()
        status, after_restart, _ = owner_one.request(
            "/bff/business/purchase-documents/read",
            {"businessId": business_one, "documentId": document_id},
        )
        assert status == 200 and after_restart["document"] == read["document"], (
            "The same purchase document did not read back after the Commerce host restart: "
            f"{status} {after_restart}."
        )
        status, documents_after_restart, _ = owner_one.request(
            "/bff/business/purchase-documents/list", {"businessId": business_one},
        )
        assert status == 200
        assert sorted(item["documentId"] for item in documents_after_restart["documents"]) \
            == documents_before_restart, (
                "The Commerce restart changed the stored document set; no duplicate must appear."
            )
        status, invalid_quantity, _ = owner_one.request(
            document_path, {**purchase_document, "quantity": "abc"}, {"Idempotency-Key": str(uuid.uuid4())},
        )
        assert status == 400, f"K03 invalid quantity returned {status} ({invalid_quantity})."
        assert owner_one.request(
            document_path, {**purchase_document, "owner": {"type": "BUSINESS", "id": business_two}},
            {"Idempotency-Key": str(uuid.uuid4())},
        )[0] == 400
        owner_two.csrf()
        assert owner_two.request("/bff/business/purchase-documents/list", {"businessId": business_one})[0] == 403, (
            "K03 purchase document cost data leaked across a Business boundary"
        )
        assert customer.request(
            "/bff/business/purchase-documents/read", {"businessId": business_one, "documentId": document_id},
        )[0] == 403
        print("K03 PURCHASE DOCUMENT PASS: OPENING and PURCHASE recorded on the canonical catalog, TOMAN and IRR bases accepted as integers, list and read return the stored document, replay and 409 conflict hold, invalid input is refused, and purchase cost stays owner-only.")
        managed_panels = subprocess.run(
            ["node", str(araz_root / "e2e/managed-panels.mjs")],
            input=json.dumps({
                "origin": origin,
                "mobile": owner_one_contact,
                "password": owner_one_password,
                "businessId": business_one,
                "nonOwnerEmail": customer_email,
                "nonOwnerPassword": customer_password,
            }),
            text=True, encoding="utf-8", errors="replace", capture_output=True, timeout=300,
            env=child_environment({
                "SMARTCORE_BROWSER_EXECUTABLE": os.environ["SMARTCORE_BROWSER_EXECUTABLE"],
            } if os.environ.get("SMARTCORE_BROWSER_EXECUTABLE") else {}),
        )
        assert managed_panels.returncode == 0, (
            "Araz managed-panel Chromium acceptance failed "
            f"({managed_panels.stderr[-4000:].strip() or 'no diagnostic'})."
        )
        print(managed_panels.stdout.strip())

    self_service_lines = [
        line.removeprefix("P01_SELF_SERVICE_BUSINESSES ")
        for line in araz_browser.stdout.splitlines()
        if line.startswith("P01_SELF_SERVICE_BUSINESSES ")
    ]
    assert len(self_service_lines) == 1, "Araz Chromium did not return self-service Business persistence identifiers."
    self_service_businesses = json.loads(self_service_lines[0])
    assert len(self_service_businesses) == 3
    assert len({entry["businessId"] for entry in self_service_businesses}) == 3
    capability_audit_lines = [
        line.removeprefix("P01_CAPABILITY_AUDIT_PROOF ")
        for line in araz_browser.stdout.splitlines()
        if line.startswith("P01_CAPABILITY_AUDIT_PROOF ")
    ]
    assert len(capability_audit_lines) == 1, "Araz Chromium did not return capability audit request references."
    capability_audit_proof = json.loads(capability_audit_lines[0])
    assert capability_audit_proof["businessId"] == business_one
    assert len(capability_audit_proof["requestIds"]) == 5
    assert len(set(capability_audit_proof["requestIds"])) == 5
    capability_audit = business_fixture(
        "capability-operation-audit",
        businessId=business_one,
        requestIds=capability_audit_proof["requestIds"],
    )
    assert len(capability_audit) == 5, "UI, no-op, serialized concurrent writes, and restore must each persist once."
    capability_events = {
        event["requestId"]: event for event in capability_audit
    }
    assert set(capability_events) == set(capability_audit_proof["requestIds"])
    expected_configured = sorted(capability_audit_proof["configuredCapabilities"])
    expected_initial = sorted(capability_audit_proof["initialCapabilities"])
    for event in capability_audit:
        assert set(event) == {
            "actorPersonId", "requestId", "operationType", "reasonCode",
            "capabilitiesBefore", "capabilitiesAfter", "requestFingerprint", "recordedAt",
        }
        assert event["actorPersonId"] == people["ownerOne"]
        assert event["requestFingerprint"] is not None
        assert len(event["requestFingerprint"]) == 64
        assert event["reasonCode"] == "OWNER_CAPABILITY_CONFIGURATION"
    ui_event = capability_events[capability_audit_proof["requestIds"][0]]
    noop_event = capability_events[capability_audit_proof["requestIds"][1]]
    concurrent_events = [
        capability_events[request_id] for request_id in capability_audit_proof["requestIds"][2:4]
    ]
    restore_event = capability_events[capability_audit_proof["requestIds"][4]]
    assert ui_event["operationType"] == "CAPABILITIES_CONFIGURED"
    assert sorted(ui_event["capabilitiesAfter"]) == expected_configured
    assert sorted(ui_event["capabilitiesBefore"]) != expected_configured
    assert noop_event["operationType"] == "CAPABILITIES_UNCHANGED"
    assert noop_event["capabilitiesBefore"] == noop_event["capabilitiesAfter"]
    concurrent_chains = [
        (first, second)
        for first in concurrent_events
        for second in concurrent_events
        if first is not second
        and sorted(first["capabilitiesBefore"]) == expected_configured
        and second["capabilitiesBefore"] == first["capabilitiesAfter"]
    ]
    assert len(concurrent_chains) == 1, "Concurrent configuration did not persist one serialized before/after chain."
    first_concurrent, second_concurrent = concurrent_chains[0]
    assert sorted(restore_event["capabilitiesAfter"]) == expected_initial
    assert restore_event["capabilitiesBefore"] == second_concurrent["capabilitiesAfter"]
    assert {event["operationType"] for event in concurrent_events} <= {
        "CAPABILITIES_CONFIGURED", "CAPABILITIES_UNCHANGED",
    }
    print("BFF CAPABILITY AUDIT PASS: actual Araz UI request, replay/conflict, no-op, serialized concurrent selections and restore are verified from PostgreSQL with the authenticated owner actor.")

    invitation_browser_environment = {
        "SMARTCORE_BROWSER_DOTNET": dotnet,
        "SMARTCORE_BROWSER_REGISTRATION_FIXTURE": str(
            root / "tests/SmartCore.Identity.Tests/bin/Release/net10.0/SmartCore.Identity.Tests.dll"
        ),
        "SMARTCORE_BROWSER_REGISTRATION_CONNECTION": env["ConnectionStrings__Bff"],
        "SMARTCORE_BROWSER_REGISTRATION_MAC_KEY": identity_env["Identity__MacKey"],
        "SMARTCORE_BROWSER_REGISTRATION_MATERIAL_KEY": identity_env["Identity__MaterialKey"],
        "SMARTCORE_BROWSER_REGISTRATION_INBOX_KEY": identity_env["Identity__DevInboxKey"],
        "SMARTCORE_BROWSER_REGISTRATION_IDENTITY_ORIGIN": identity_origin(),
    }
    if os.environ.get("SMARTCORE_BROWSER_EXECUTABLE"):
        invitation_browser_environment["SMARTCORE_BROWSER_EXECUTABLE"] = os.environ["SMARTCORE_BROWSER_EXECUTABLE"]
    invitation_browser = subprocess.run(
        ["node", str(araz_root / "e2e/invitation-flow.mjs")],
        input=json.dumps({
            "origin": origin,
            "owner": {"mobile": owner_one_contact, "password": owner_one_password},
            "businessId": business_one,
            "businessName": business_names[business_one],
            "otherBusinessId": business_two,
            "approvalEnabled": os.environ.get("SMARTCORE_GROWTH_REFERRAL_E2E") == "yes",
            "invitees": {
                "approve": {
                    "mobile": invitation_approval_contact,
                    "password": invitation_approval_password,
                    "personId": people["invitationApproval"],
                    "displayName": "TEST-ONLY invitation approval customer",
                },
                "reject": {
                    "mobile": invitation_rejection_contact,
                    "password": invitation_rejection_password,
                    "personId": people["invitationRejection"],
                    "displayName": "TEST-ONLY invitation rejection customer",
                },
                "revoke": {
                    "mobile": owner_two_contact,
                    "password": owner_two_password,
                    "personId": people["ownerTwo"],
                },
                "newUser": {
                    "mobile": invitation_new_user_contact,
                    "password": invitation_new_user_password,
                    "displayName": "TEST-ONLY new invitation customer",
                },
            },
        }),
        text=True, encoding="utf-8", errors="replace", capture_output=True, timeout=180,
        env=child_environment(invitation_browser_environment),
    )
    assert invitation_browser.returncode == 0, (
        f"Araz invitation Chromium acceptance failed ({invitation_browser.stderr.strip() or 'no diagnostic'})."
    )
    new_user_evidence = next(
        (line[len("ARAZ_NEW_INVITATION_ACCEPTED "):]
         for line in invitation_browser.stdout.splitlines()
         if line.startswith("ARAZ_NEW_INVITATION_ACCEPTED ")),
        None,
    )
    assert new_user_evidence, "The new-user Chromium flow did not return its private Person test evidence."
    new_user_person_id = json.loads(new_user_evidence)["personId"]
    new_user_relationship = business_fixture(
        "customer-relationship",
        adminConnection=admin_connection,
        businessId=business_one,
        personId=new_user_person_id,
    )
    assert new_user_relationship and new_user_relationship["status"] == "PendingApproval"
    assert new_user_relationship["introducerPersonId"] == people["ownerOne"]
    assert new_user_relationship["sourceInvitationId"], (
        "The Identity-registered Person must own the single pending Business relationship created by this invitation."
    )
    print(invitation_browser.stdout.strip())

    # Stopping the private Business host exercises a controlled downstream outage
    # without mutating PostgreSQL login state.
    business_control["stop"]()
    try:
        status, data, _ = customer.business(business_one)
        assert status == 503 and data["code"] == "BFF_UNAVAILABLE"
        assert "__Host-smartcore-session" in customer.cookies
        assert customer.businesses()[0] == 503
    finally:
        business_control["start"]()
    assert customer.business(business_one)[0] == 200

    # Membership revocation is checked on every request and affects only that store.
    business_fixture("membership-status", businessId=business_one, personId=people["customer"], status="Rejected")
    assert customer.business(business_one)[0] == 404
    assert customer.business(business_two)[0] == 404

    account_fixture = root / "tests/SmartCore.Identity.Tests/bin/Release/net10.0/SmartCore.Identity.Tests.dll"

    def private_account_fixture(action, cookie):
        fixture_input = {
            "Connection": env["ConnectionStrings__Bff"],
            "IdentityConnection": env["ConnectionStrings__Bff"],
            "MacKey": env["Bff__SessionMacKey"],
            "MaterialKey": env["Bff__SessionMaterialKey"],
            "Action": action,
            "Cookie": cookie,
        }
        changed = subprocess.run(
            [dotnet, str(account_fixture), "--browser-account-fixture"],
            input=json.dumps(fixture_input) + "\n", text=True, capture_output=True, timeout=30,
            env=child_environment({
                "SMARTCORE_TEST_ALLOW_RESET": "yes",
                "SMARTCORE_TEST_ENGINE": "P01 isolated PostgreSQL 18 test database",
            }),
        )
        assert changed.returncode == 0, "Private BFF session fixture failed."
        return json.loads(changed.stdout.strip().splitlines()[-1])

    expired_cookie = private_account_fixture(
        "CreateExpiredBffSession", customer.cookies["__Host-smartcore-session"]
    )["Cookie"]
    expired = Browser()
    expired.cookies["__Host-smartcore-session"] = expired_cookie
    expired.csrf()
    status, data, _ = expired.business(business_two)
    assert status == 401 and data["code"] == "REAUTHENTICATION_REQUIRED"
    assert "__Host-smartcore-session" not in expired.cookies
    private_account_fixture("DeleteSession", expired_cookie)

    # Identity's live /me expiry is honored through the existing opaque BFF session.
    private_account_fixture("ExpireIdentity", customer.cookies["__Host-smartcore-session"])
    status, data, _ = customer.business(business_two)
    assert status == 401 and data["code"] == "REAUTHENTICATION_REQUIRED"
    assert "__Host-smartcore-session" not in customer.cookies
    customer.csrf()
    assert customer.businesses()[0] == 401

    # The existing BFF logout intent terminates Business access; an old opaque cookie
    # cannot revive a new Business read even with a fresh anonymous CSRF token.
    old_cookie = owner_two.cookies["__Host-smartcore-session"]
    assert owner_two.request("/bff/logout", {})[0] == 204
    owner_two.cookies = {"__Host-smartcore-session": old_cookie}
    owner_two.csrf()
    status, data, _ = owner_two.business(business_two)
    assert status == 401 and data["code"] == "REAUTHENTICATION_REQUIRED"
    owner_two.csrf()
    assert owner_two.businesses()[0] == 401

    result_path = os.environ.get("SMARTCORE_OWNER_PROVISIONING_TEST_RESULT")
    assert result_path, "Owner provisioning persistence result path is required."
    Path(result_path).write_text(json.dumps({
        "businessIds": [business_one, business_two],
        "requestIds": [operation_one, operation_two, conflict_operation, invalid_person_operation],
        "selfServiceBusinesses": self_service_businesses,
        "capabilityAuditProof": capability_audit_proof,
    }) + "\n", encoding="utf-8")
    print("BFF BUSINESS HTTP PASS: live Identity /me, separate Araz-store/Faghih-institution owners, Araz-only customer membership, cross-Business isolation, no/invalid/expired session, mobile-origin and body tampering rejection, per-request membership revocation, Identity expiry, logout, Business host outage and loopback service authentication.")
