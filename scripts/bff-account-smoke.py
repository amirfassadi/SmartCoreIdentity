"""B1 host infrastructure only: two real processes, encrypted DP ring and JSON routing.
Real private Identity account HTTP acceptance; browser coverage is a separate assertion.
"""
import base64
import json
import os
from pathlib import Path
import secrets
import ssl
import runpy
import socket
import threading
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.request
import yaml

root = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(root / 'tools'))
from check_bff_browser_contract import validate_live_response as validate_response
from bff_browser_contract import load_contract
from bff_test_ports import (
    araz_bff_ports, araz_host, araz_ingress_port, araz_origin, assert_ports_available,
    business_port as test_business_port, faghih_bff_ports, faghih_frontend_port, faghih_host, faghih_ingress_port,
    growth_port as test_growth_port,
    faghih_origin, identity_origin, identity_port as test_identity_port, identity_web_port, loopback_bind_host,
)
b3 = os.environ.get('SMARTCORE_B3') == 'yes'
b2 = os.environ.get('SMARTCORE_B2') == 'yes' or b3
dual_frontend = os.environ.get('SMARTCORE_DUAL_FRONTEND_E2E') == 'yes'
contract = load_contract(registration=True,recovery=b3)
dotnet = os.environ.get('SMARTCORE_DOTNET', 'dotnet')
identity_port_value = test_identity_port()
business_port_value = test_business_port()
inventory_e2e = os.environ.get('SMARTCORE_INVENTORY_WRITE_E2E') == 'yes'
inventory_port_value = int(os.environ.get('SMARTCORE_INVENTORY_E2E_PORT', '5281'))
commerce_port_value = int(os.environ.get('SMARTCORE_COMMERCE_E2E_PORT', '5282'))
finance_e2e = os.environ.get('SMARTCORE_FINANCE_E2E') == 'yes'
finance_port_value = int(os.environ.get('SMARTCORE_FINANCE_E2E_PORT', '5283'))
growth_e2e = os.environ.get('SMARTCORE_GROWTH_REFERRAL_E2E') == 'yes'
growth_port_value = test_growth_port() if growth_e2e else None
bff_ports = araz_bff_ports()
faghih_bff_port_values = faghih_bff_ports() if dual_frontend else ()
araz_external_origin = araz_origin()
faghih_external_origin = faghih_origin() if dual_frontend else None
business_internal_origin = f'http://127.0.0.1:{business_port_value}/'
listeners = [
    ('127.0.0.1', identity_port_value),
    (loopback_bind_host(araz_host()), araz_ingress_port()),
]
listeners.extend(('127.0.0.1', port) for port in bff_ports)
listeners.extend(('127.0.0.1', port + 100) for port in bff_ports)
if os.environ.get('SMARTCORE_BUSINESS_E2E') == 'yes':
    listeners.append(('127.0.0.1', business_port_value))
if inventory_e2e:
    if os.environ.get('SMARTCORE_BUSINESS_E2E') != 'yes':
        raise AssertionError('Inventory HTTP acceptance requires the live Business acceptance harness.')
    assert os.environ.get('SMARTCORE_INVENTORY_TEST_RUNTIME_URL')
    assert os.environ.get('SMARTCORE_COMMERCE_TEST_RUNTIME_URL')
    listeners.extend([
        ('127.0.0.1', inventory_port_value),
        ('127.0.0.1', commerce_port_value),
    ])
if finance_e2e:
    if not inventory_e2e:
        raise AssertionError('Finance HTTP acceptance requires the live Inventory write harness.')
    assert os.environ.get('SMARTCORE_FINANCE_TEST_RUNTIME_URL')
    listeners.append(('127.0.0.1', finance_port_value))
if growth_e2e:
    if not b2 and os.environ.get('SMARTCORE_BUSINESS_E2E') != 'yes':
        raise AssertionError('Growth acceptance requires the B2 registration or live Business harness.')
    assert os.environ.get('SMARTCORE_GROWTH_TEST_DATABASE_URL'), 'Set the isolated Growth test database URL.'
    listeners.append(('127.0.0.1', growth_port_value))
if os.environ.get('SMARTCORE_BROWSER_E2E') == 'yes':
    listeners.append(('127.0.0.1', identity_web_port()))
if dual_frontend:
    listeners.extend([
        (loopback_bind_host(faghih_host()), faghih_ingress_port()),
        ('127.0.0.1', faghih_frontend_port()),
    ])
    listeners.extend(('127.0.0.1', port) for port in faghih_bff_port_values)
    listeners.extend(('127.0.0.1', port + 100) for port in faghih_bff_port_values)
assert_ports_available(listeners)
business_origin = business_internal_origin
assembly = str(root / 'src/SmartCore.Identity.Bff.Host/bin/Release/net10.0/SmartCore.Identity.Bff.Host.dll')
opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))

def run(env, flag, text=''):
    return subprocess.run([dotnet, assembly, flag], env=env, input=text, text=True, capture_output=True, timeout=30)

def process_environment(values=None):
    allowed = {
        'PATH', 'SYSTEMROOT', 'WINDIR', 'HOMEDRIVE', 'HOMEPATH', 'USERPROFILE',
        'LOCALAPPDATA', 'APPDATA', 'TEMP', 'TMP', 'DOTNET_ROOT', 'DOTNET_CLI_HOME',
        'NUGET_PACKAGES',
    }
    result = {key: value for key, value in os.environ.items() if key in allowed}
    result.update(values or {})
    return result

with tempfile.TemporaryDirectory(prefix='smartcore-bff-host-') as scratch:
    directory = Path(scratch); (directory / 'ring').mkdir(mode=0o700)
    growth_log_path = directory / 'growth.stderr'
    bff_log_path = directory / 'bff.stderr'
    growth_log = growth_log_path.open('a', encoding='utf-8')
    bff_log = bff_log_path.open('a', encoding='utf-8')
    password = secrets.token_urlsafe(32)
    subprocess.run(['openssl','req','-x509','-newkey','rsa:2048','-keyout',str(directory/'key.pem'),'-out',str(directory/'cert.pem'),'-days','1','-nodes','-subj','/CN=SmartCore local B1 proof'], check=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    subprocess.run(['openssl','pkcs12','-export','-out',str(directory/'wrap.pfx'),'-inkey',str(directory/'key.pem'),'-in',str(directory/'cert.pem'),'-passout','stdin'], input=(password+'\n').encode(), check=True, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    growth_keys = {
        'identity': secrets.token_urlsafe(32),
        'business': secrets.token_urlsafe(32),
        'bff': secrets.token_urlsafe(32),
    } if growth_e2e else {}
    growth_platform_id = '11111111-1111-4111-8111-111111111111'
    growth_origin = f'http://127.0.0.1:{growth_port_value}' if growth_e2e else None
    env = process_environment({'ASPNETCORE_ENVIRONMENT':'Testing', 'ASPNETCORE_URLS':f'http://127.0.0.1:{bff_ports[0]}',
        'ConnectionStrings__Bff':os.environ.get('ConnectionStrings__Bff', 'Host=127.0.0.1;Database=unused_config_only'),
        'ConnectionStrings__BffMigration':os.environ.get('ConnectionStrings__BffMigration', ''),
        'Bff__ExternalOrigin':araz_external_origin, 'Bff__IdentityOrigin':identity_origin()+'/', 'Bff__ClientKey':secrets.token_urlsafe(32), 'Bff__ReceiptKey':secrets.token_urlsafe(32),
        'Bff__SessionMacKey':base64.b64encode(secrets.token_bytes(32)).decode(), 'Bff__SessionMaterialKey':base64.b64encode(secrets.token_bytes(32)).decode(),
        'Bff__BusinessReadEnabled':'true' if os.environ.get('SMARTCORE_BUSINESS_E2E') == 'yes' else 'false',
        'Bff__BusinessCreationEnabled':'true' if os.environ.get('SMARTCORE_BUSINESS_E2E') == 'yes' else 'false',
        'Bff__BusinessCapabilityConfigurationEnabled':'true'
            if os.environ.get('SMARTCORE_BUSINESS_E2E') == 'yes' else 'false',
        'Bff__BusinessInvitationAcceptanceEnabled':'true' if os.environ.get('SMARTCORE_BUSINESS_E2E') == 'yes' else 'false',
        'Bff__BusinessInvitationIssuanceEnabled':'true' if os.environ.get('SMARTCORE_BUSINESS_E2E') == 'yes' else 'false',
        'Bff__BusinessCustomerIntroductionsEnabled':'true'
            if os.environ.get('SMARTCORE_BUSINESS_E2E') == 'yes' else 'false',
        'Bff__BusinessCustomerIntroducerApprovalEnabled':'true'
            if os.environ.get('SMARTCORE_BUSINESS_E2E') == 'yes' and growth_e2e else 'false',
        'Bff__BusinessOrigin':business_origin,
        'Bff__BusinessServiceKey':secrets.token_urlsafe(32),
        'Bff__InventoryWriteEnabled':'true' if inventory_e2e else 'false',
        'Bff__CommerceCatalogEnabled':'true' if inventory_e2e else 'false',
        'Bff__TradingManualRatesEnabled':'true' if inventory_e2e else 'false',
        'Bff__AccountsEnabled':'true', 'Bff__RegistrationEnabled':'true', 'Bff__RecoveryEnabled':'true' if b3 else 'false', 'Bff__DataProtection__KeyRing':str(directory/'ring'), 'Bff__DataProtection__CertificatePath':str(directory/'wrap.pfx'), 'Bff__DataProtection__CertificatePassword':password}
    )
    if growth_e2e:
        env.update({
            'Bff__PlatformReferralEnabled':'true',
            'Bff__GrowthOrigin':growth_origin,
            'Bff__GrowthSourceKey':growth_keys['bff'],
            'Bff__PlatformId':growth_platform_id,
        })
    if inventory_e2e:
        env.update({
            'Bff__InventoryOrigin':f'http://127.0.0.1:{inventory_port_value}/',
            'Bff__InventoryServiceKey':os.environ['SMARTCORE_INVENTORY_BFF_SERVICE_KEY'],
            'Bff__CommerceCatalogOrigin':os.environ['SMARTCORE_COMMERCE_CATALOG_ORIGIN'],
            'Bff__CommerceCatalogServiceKey':os.environ['SMARTCORE_COMMERCE_BFF_SERVICE_KEY'],
        })
    if finance_e2e:
        env.update({
            'Bff__FinanceEnabled':'true',
            'Bff__FinanceOrigin':f'http://127.0.0.1:{finance_port_value}/',
            'Bff__FinanceServiceKey':os.environ['SMARTCORE_FINANCE_BFF_SERVICE_KEY'],
        })
    if os.environ.get('SMARTCORE_ARAZ_WEB_ENABLED') == 'true':
        web_root = Path(os.environ.get(
            'SMARTCORE_ARAZ_WEB_ROOT',
            root.parent / 'arazgoldgalery' / 'public',
        )).resolve()
        assert (web_root / 'index.html').is_file(), 'Araz web root is missing index.html.'
        env['Bff__ArazWebRoot'] = str(web_root)
        print(f'ARAZ STATIC WEB ROOT CONFIGURED: {web_root}')
    validation = run(env, '--validate-config')
    assert validation.returncode == 0
    if env.get('Bff__ArazWebRoot'):
        assert 'Araz static hosting enabled.' in validation.stdout
    for overrides in [{'ASPNETCORE_ENVIRONMENT':'Production'}, {'ASPNETCORE_URLS':'http://0.0.0.0:5171'}, {'Bff__DataProtection__CertificatePath':str(directory/'missing.pfx')}, {'Bff__ReceiptKey':env['Bff__ClientKey']}, {'Bff__ExternalOrigin':'http://localhost:7443'}]:
        assert run({**env, **overrides}, '--validate-config').returncode != 0
    first = run(env, '--keyring-proof'); assert first.returncode == 0
    protected = first.stdout.strip().splitlines()[-1]
    second = run({**env, 'ASPNETCORE_URLS':f'http://127.0.0.1:{bff_ports[1]}'}, '--keyring-proof', protected+'\n')
    assert second.returncode == 0 and 'Shared encrypted key ring proof accepted.' in second.stdout
    keys = list((directory/'ring').glob('key-*.xml')); assert keys
    assert all('encryptedSecret' in key.read_text() and '<masterKey' not in key.read_text() for key in keys)
    print('BFF host config PASS: Production/public bind/missing certificate/equal keys rejected; two-process encrypted shared-ring proof accepted.')
    if '--config-only' in sys.argv:
        sys.exit(0)
    assert os.environ.get('ConnectionStrings__Bff'), 'Provide a disposable PostgreSQL 17+ test database'
    # TLS endpoints use their own key, separate from Data Protection wrapping material.
    subprocess.run(['openssl','req','-x509','-newkey','rsa:2048','-nodes','-days','1','-subj','/CN=localhost','-addext','subjectAltName=DNS:localhost,IP:127.0.0.1,IP:127.0.0.2','-keyout',str(directory/'tls.key'),'-out',str(directory/'tls.crt')],check=True,stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL)
    subprocess.run(['openssl','pkcs12','-export','-out',str(directory/'tls.pfx'),'-inkey',str(directory/'tls.key'),'-in',str(directory/'tls.crt'),'-passout','stdin'],input=(password+'\n').encode(),check=True,stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL)
    env['SMARTCORE_ACCOUNT_TLS_CERT']=str(directory/'tls.crt')
    identity_migration_connection = os.environ.get('SMARTCORE_TEST_IDENTITY_MIGRATION_CONNECTION', '')
    if not identity_migration_connection.startswith('Host='):
        raise AssertionError('A dedicated Npgsql key/value Identity migration connection string is required.')
    identity_env = process_environment({
        'ASPNETCORE_ENVIRONMENT':'Development', 'ASPNETCORE_URLS':f'http://127.0.0.1:{identity_port_value}',
        'ConnectionStrings__Identity':os.environ.get('SMARTCORE_TEST_IDENTITY_CONNECTION', env['ConnectionStrings__Bff']),
        'ConnectionStrings__IdentityMigration':identity_migration_connection,
        'Identity__MacKey':base64.b64encode(secrets.token_bytes(32)).decode(),
        'Identity__MaterialKey':base64.b64encode(secrets.token_bytes(32)).decode(),
        'Identity__AccessSigningKey':base64.b64encode(secrets.token_bytes(32)).decode(),
        'Identity__RefreshReceiptKey':env['Bff__ReceiptKey'], 'Identity__BffClientKey':env['Bff__ClientKey'],
        'Identity__AuthenticationEnabled':'true','Identity__WorkerEnabled':'false' if b2 else 'true','Identity__DevInboxKey':secrets.token_urlsafe(32),
        'Identity__InvitationContactProofEnabled':'true' if os.environ.get('SMARTCORE_BUSINESS_E2E') == 'yes' else 'false',
        'Identity__OwnerProvisioningEnabled':'true' if os.environ.get('SMARTCORE_IDENTITY_OWNER_PROVISIONING_KEY') else 'false'})
    if growth_e2e:
        identity_env.update({
            'Identity__GrowthAttributionDeliveryEnabled':'true',
            'Identity__GrowthPlatformId':growth_platform_id,
            'Identity__GrowthEventsOrigin':growth_origin,
            'Identity__GrowthSourceKey':growth_keys['identity'],
        })
    if os.environ.get('SMARTCORE_IDENTITY_OWNER_PROVISIONING_KEY'):
        identity_env['Identity__OwnerProvisioningKey'] = os.environ['SMARTCORE_IDENTITY_OWNER_PROVISIONING_KEY']
    if os.environ.get('SMARTCORE_BUSINESS_E2E') == 'yes':
        identity_env['Identity__InvitationProofServiceKey'] = os.environ['SMARTCORE_IDENTITY_INVITATION_PROOF_SERVICE_KEY']
    if b3:
        (directory/'operator').mkdir(mode=0o700)
        identity_env.update(Identity__PasswordChangeEnabled='true',Identity__RecoveryEnrollmentEnabled='true',Identity__PasswordChangeWorkerEnabled='false',Identity__AuthOperatorKey=secrets.token_urlsafe(32),Identity__AuthOperatorSocket=str(directory/'operator'/'recovery.sock'),Identity__ApplicationPort=str(identity_port_value))
    identity_assembly=str(root/'src/SmartCore.Identity.Api/bin/Release/net10.0/SmartCore.Identity.Api.dll')
    subprocess.run([dotnet,identity_assembly,'--migrate'],env=identity_env,check=True,stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL)
    if not env['ConnectionStrings__BffMigration']:
        raise AssertionError('A dedicated BFF migration connection is required.')
    bff_assembly=str(root/'src/SmartCore.Identity.Bff.Host/bin/Release/net10.0/SmartCore.Identity.Bff.Host.dll')
    subprocess.run([dotnet,bff_assembly,'--migrate'],env=env,check=True,stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL)
    processes = []
    business_role = None
    business_control = None
    growth_control = None
    try:
        if growth_e2e:
            growth_env = process_environment({
                'GROWTH_ENVIRONMENT':'Testing',
                'GROWTH_HTTP_HOST':'127.0.0.1',
                'GROWTH_HTTP_PORT':str(growth_port_value),
                'GROWTH_PLATFORM_ID':growth_platform_id,
                'GROWTH_DATABASE_URL':os.environ['SMARTCORE_GROWTH_TEST_DATABASE_URL'],
                'GROWTH_IDENTITY_SOURCE_KEY':growth_keys['identity'],
                'GROWTH_BUSINESS_SOURCE_KEY':growth_keys['business'],
                'GROWTH_IDENTITY_BFF_SOURCE_KEY':growth_keys['bff'],
                'GROWTH_PLATFORM_REFERRALS_ENABLED':'true',
            })

            def start_growth():
                process = subprocess.Popen(
                    ['node',str(Path(os.environ['SMARTCORE_GROWTH_HOST_CWD'])/'src/http/growthEventHost.js')],
                    cwd=os.environ['SMARTCORE_GROWTH_HOST_CWD'],env=growth_env,
                    stdout=subprocess.DEVNULL,stderr=growth_log,
                )
                processes.append(process)
                for _ in range(100):
                    assert process.poll() is None,'Private Growth receiver exited before readiness'
                    try:
                        with socket.create_connection(('127.0.0.1',growth_port_value),timeout=1):
                            return process
                    except OSError:
                        time.sleep(.1)
                raise AssertionError('Private Growth receiver readiness timed out')

            def stop_growth():
                process = growth_control['process']
                if process.poll() is None:
                    process.terminate()
                    process.wait(timeout=10)

            growth_control = {'start':start_growth,'stop':stop_growth,'process':start_growth()}
            print('HEALTH PASS: private Growth receiver is connected to its isolated PostgreSQL test database.')
        business_e2e = os.environ.get('SMARTCORE_BUSINESS_E2E') == 'yes'
        if business_e2e:
            admin_connection = os.environ.get('SMARTCORE_BUSINESS_ADMIN_DATABASE_URL')
            assert admin_connection, 'Set SMARTCORE_BUSINESS_ADMIN_DATABASE_URL to the disposable shared PostgreSQL database.'
            owner_provisioning_key = os.environ.get('SMARTCORE_IDENTITY_OWNER_PROVISIONING_KEY')
            assert owner_provisioning_key, 'A dedicated Identity owner eligibility key is required for self-service Business acceptance.'
            fixture = subprocess.run(
                ['node',str(root.parent/'SmartCoreBusiness/tests/businessAccountFixture.js')],
                input=json.dumps({'action':'provision','adminConnection':admin_connection}),
                text=True,capture_output=True,timeout=30,
            )
            assert fixture.returncode == 0, f'Could not provision the disposable least-privilege Business database login ({fixture.stderr.strip()}).'
            provisioned = json.loads(fixture.stdout)
            business_role = provisioned['role']
            env['SMARTCORE_BUSINESS_RUNTIME_ROLE'] = business_role
            business_env = process_environment({
                'BUSINESS_ENVIRONMENT':'Testing',
                'BUSINESS_INTERNAL_HOST':'127.0.0.1',
                'BUSINESS_INTERNAL_PORT':str(business_port_value),
                'BUSINESS_DATABASE_URL':os.environ.get('SMARTCORE_TEST_BUSINESS_RUNTIME_URL',provisioned['databaseUrl']),
                'BUSINESS_IDENTITY_ORIGIN':identity_origin()+'/',
                'BUSINESS_IDENTITY_CLIENT_KEY':env['Bff__ClientKey'],
                'BUSINESS_SELF_SERVICE_CREATION_ENABLED':'true',
                'BUSINESS_IDENTITY_OWNER_PROVISIONING_KEY':owner_provisioning_key,
                'BUSINESS_BFF_SERVICE_KEY':env['Bff__BusinessServiceKey'],
                'BUSINESS_IDENTITY_INVITATION_PROOF_KEY':os.environ['SMARTCORE_IDENTITY_INVITATION_PROOF_SERVICE_KEY'],
                'BUSINESS_INVITATION_ACCEPTANCE_ENABLED':'true',
                'BUSINESS_INVITATION_ISSUANCE_ENABLED':'true',
                'BUSINESS_CUSTOMER_INTRODUCER_READ_ENABLED':'true',
                'BUSINESS_CUSTOMER_INTRODUCER_APPROVAL_ENABLED':'true' if growth_e2e else 'false',
                'BUSINESS_CUSTOMER_ADMIN_ENABLED':'true',
                'BUSINESS_CAPABILITY_CONFIGURATION_ENABLED':'true',
                **({
                    'BUSINESS_GROWTH_DELIVERY_ENABLED':'true',
                    'BUSINESS_GROWTH_PLATFORM_ID':growth_platform_id,
                    'BUSINESS_GROWTH_EVENTS_ORIGIN':growth_origin,
                    'BUSINESS_GROWTH_SOURCE_KEY':growth_keys['business'],
                } if growth_e2e else {}),
                'BUSINESS_INVENTORY_SERVICE_KEY':os.environ['SMARTCORE_BUSINESS_INVENTORY_SERVICE_KEY'] if inventory_e2e else '',
                'BUSINESS_FINANCE_SERVICE_KEY':os.environ['SMARTCORE_BUSINESS_FINANCE_SERVICE_KEY'] if finance_e2e else '',
                'BUSINESS_COMMERCE_CATALOG_SERVICE_KEY':os.environ['SMARTCORE_BUSINESS_COMMERCE_CATALOG_SERVICE_KEY'] if inventory_e2e else '',
            })
            business_process_holder = {'process':None}
            def start_business():
                process = subprocess.Popen(
                    ['node',str(root.parent/'SmartCoreBusiness/src/http/businessReadHost.js')],
                    cwd=root.parent/'SmartCoreBusiness',env=business_env,
                    stdout=subprocess.DEVNULL,
                )
                business_process_holder['process'] = process
                processes.append(process)
                for _ in range(100):
                    assert process.poll() is None, 'Business read host exited before readiness'
                    try:
                        if opener.open(f'{business_internal_origin}health/ready',timeout=1).status == 204: return
                    except OSError: pass
                    time.sleep(.1)
                raise AssertionError('Business read host readiness timed out')

            def stop_business():
                process = business_process_holder['process']
                if process is not None and process.poll() is None:
                    process.terminate()
                    process.wait(timeout=10)

            def stop_commerce():
                process = commerce_process_holder['process']
                if process is not None and process.poll() is None:
                    process.terminate()
                    process.wait(timeout=10)

            def start_commerce():
                start_private_host(
                    commerce_env, Path('src/http/commerceInventoryReferenceHost.js'),
                    Path(os.environ['SMARTCORE_COMMERCE_HOST_CWD']), commerce_process_holder,
                    commerce_port_value, 'Commerce inventory-reference',
                )

            business_control = {
                'start':start_business,'stop':stop_business,
                'commerce_stop':stop_commerce,'commerce_start':start_commerce,
            }
            if finance_e2e:
                def start_finance():
                    start_private_host(
                        finance_env, Path('src/http/financeHost.js'),
                        Path(os.environ['SMARTCORE_FINANCE_HOST_CWD']), finance_process_holder,
                        finance_port_value, 'Finance',
                    )
                    print('HEALTH PASS: private Finance host uses its isolated runtime PostgreSQL role.')
                business_control['finance_start'] = start_finance
            if finance_e2e:
                assert inventory_e2e
                finance_env = process_environment({
                    'FINANCE_ENVIRONMENT':'Testing',
                    'FINANCE_INTERNAL_HOST':'127.0.0.1',
                    'FINANCE_INTERNAL_PORT':str(finance_port_value),
                    'FINANCE_DATABASE_URL':os.environ['SMARTCORE_FINANCE_TEST_RUNTIME_URL'],
                    'FINANCE_BFF_SERVICE_KEY':os.environ['SMARTCORE_FINANCE_BFF_SERVICE_KEY'],
                    'FINANCE_BUSINESS_SERVICE_KEY':os.environ['SMARTCORE_FINANCE_BUSINESS_SERVICE_KEY'],
                    'FINANCE_BUSINESS_ORIGIN':business_internal_origin,
                })
                finance_process_holder = {'process':None}
            if inventory_e2e:
                commerce_env = process_environment({
                    'COMMERCE_ENVIRONMENT':'Testing',
                    'COMMERCE_INTERNAL_HOST':'127.0.0.1',
                    'COMMERCE_INTERNAL_PORT':str(commerce_port_value),
                    'COMMERCE_DATABASE_URL':os.environ['SMARTCORE_COMMERCE_TEST_RUNTIME_URL'],
                    'COMMERCE_INVENTORY_SERVICE_KEY':os.environ['SMARTCORE_INVENTORY_CATALOG_SERVICE_KEY'],
                    'COMMERCE_BFF_SERVICE_KEY':os.environ['SMARTCORE_COMMERCE_BFF_SERVICE_KEY'],
                    'COMMERCE_BUSINESS_ORIGIN':business_internal_origin,
                    'COMMERCE_BUSINESS_SERVICE_KEY':os.environ['SMARTCORE_BUSINESS_COMMERCE_CATALOG_SERVICE_KEY'],
                })
                inventory_env = process_environment({
                    'INVENTORY_ENVIRONMENT':'Testing',
                    'INVENTORY_INTERNAL_HOST':'127.0.0.1',
                    'INVENTORY_INTERNAL_PORT':str(inventory_port_value),
                    'INVENTORY_DATABASE_URL':os.environ['SMARTCORE_INVENTORY_TEST_RUNTIME_URL'],
                    'INVENTORY_BFF_SERVICE_KEY':os.environ['SMARTCORE_INVENTORY_BFF_SERVICE_KEY'],
                    'INVENTORY_BUSINESS_SERVICE_KEY':os.environ['SMARTCORE_INVENTORY_BUSINESS_SERVICE_KEY'],
                    'INVENTORY_CATALOG_SERVICE_KEY':os.environ['SMARTCORE_INVENTORY_CATALOG_SERVICE_KEY'],
                    'INVENTORY_BUSINESS_ORIGIN':business_internal_origin,
                    'INVENTORY_CATALOG_ORIGIN':f'http://127.0.0.1:{commerce_port_value}/',
                })
                commerce_process_holder = {'process':None}
                inventory_process_holder = {'process':None}

                def start_private_host(environment, script, cwd, holder, port_value, name):
                    process = subprocess.Popen(
                        ['node',str(cwd/script)], cwd=cwd, env=environment,
                        stdout=subprocess.DEVNULL,
                    )
                    holder['process'] = process
                    processes.append(process)
                    for _ in range(100):
                        assert process.poll() is None, f'{name} host exited before readiness'
                        try:
                            if opener.open(f'http://127.0.0.1:{port_value}/health/ready',timeout=1).status == 204:
                                return process
                        except OSError:
                            pass
                        time.sleep(.1)
                    raise AssertionError(f'{name} host readiness timed out')

                start_private_host(
                    commerce_env, Path('src/http/commerceInventoryReferenceHost.js'),
                    Path(os.environ['SMARTCORE_COMMERCE_HOST_CWD']), commerce_process_holder,
                    commerce_port_value, 'Commerce inventory-reference',
                )
                start_private_host(
                    inventory_env, Path('src/http/inventoryHost.js'),
                    Path(os.environ['SMARTCORE_INVENTORY_HOST_CWD']), inventory_process_holder,
                    inventory_port_value, 'Inventory',
                )
                print('HEALTH PASS: private Commerce catalog and Inventory hosts use isolated runtime PostgreSQL roles.')
        identity_process=subprocess.Popen([dotnet,identity_assembly],env=identity_env,stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL)
        processes.append(identity_process)
        for _ in range(200):
            assert identity_process.poll() is None,'Identity exited before readiness'
            try:
                if opener.open(identity_origin()+'/health/ready',timeout=1).status==200:break
            except OSError:pass
            time.sleep(.1)
        else:raise AssertionError('Identity readiness timed out')
        print('HEALTH PASS: Identity /health/ready HTTP 200 (Development, isolated test database).')
        if business_e2e:
            business_control['start']()
            print(f'HEALTH PASS: Business /health/ready HTTP 204 (Testing, isolated test database, loopback port {business_port_value}).')
            if finance_e2e:
                business_control['finance_start']()
        for port in bff_ports:
            process = subprocess.Popen([dotnet, assembly], env=process_environment({**env,'ASPNETCORE_URLS':f'http://127.0.0.1:{port};https://127.0.0.1:{port+100}', 'Kestrel__Certificates__Default__Path':str(directory/'tls.pfx'), 'Kestrel__Certificates__Default__Password':password}), stdout=subprocess.DEVNULL, stderr=bff_log)
            processes.append(process)
            for _ in range(200):
                assert process.poll() is None, 'BFF host exited before readiness'
                try:
                    if opener.open(f'http://127.0.0.1:{port}/health/ready',timeout=1).status == 204: break
                except OSError: pass
                time.sleep(.1)
            else: raise AssertionError('BFF host readiness timed out')
            print(f'HEALTH PASS: BFF {port} /health/ready HTTP 204 (Testing).')
            if business_e2e:
                capabilities = json.loads(opener.open(
                    f'http://127.0.0.1:{port}/bff/preview-capabilities', timeout=5,
                ).read())
                assert capabilities.get('businessReadEnabled') is True
                assert capabilities.get('businessCreationEnabled') is True, (
                    f'BFF {port} did not enable the isolated self-service Business acceptance route.'
                )
                if finance_e2e:
                    assert capabilities.get('financePaymentsEnabled') is True, (
                        f'BFF {port} did not enable Finance payments in the acceptance route.'
                    )
                    assert capabilities.get('counterpartyBalanceEnabled') is True, (
                        f'BFF {port} did not enable counterparty balances in the acceptance route.'
                    )
            if env.get('Bff__ArazWebRoot'):
                index = opener.open(f'http://127.0.0.1:{port}/index.html', timeout=5).read().decode('utf-8')
                assert '<html lang="fa" dir="rtl">' in index, f'BFF {port} did not serve its configured index.html.'
                page = opener.open(f'http://127.0.0.1:{port}/', timeout=5).read().decode('utf-8')
                assert '<html lang="fa" dir="rtl">' in page, f'BFF {port} did not serve the configured Araz web root.'
            for path,method,status in [('/bff/register','POST',415),('/bff/password/reset/start','POST',404),('/bff/password/reset/complete','POST',415 if b3 else 404),('/bff/csrf','POST',405),('/bff/login','GET',405),('/bff/me','GET',405),('/bff/me/action','GET',405),('/bff/logout','GET',405),('/bff/csrf','GET',503),('/bff/login','POST',415)]:
                request = urllib.request.Request(f'http://127.0.0.1:{port}{path}',method=method)
                try: response = opener.open(request,timeout=5)
                except urllib.error.HTTPError as error: response = error
                assert response.status == status, (path, method, response.status, status)
                validate_response(contract,path,method,status,json.loads(response.read()),dict(response.headers.items()))
        if dual_frontend:
            faghih_database = os.environ.get('SMARTCORE_FAGHIH_BFF_CONNECTION_STRING')
            assert faghih_database, 'Set a dedicated Faghih BFF test database connection string.'
            faghih_ring = directory/'faghih-ring';faghih_ring.mkdir(mode=0o700)
            faghih_env = process_environment({
                'ASPNETCORE_ENVIRONMENT':'Testing',
                'ConnectionStrings__Bff':faghih_database,
                'ConnectionStrings__BffMigration':os.environ.get('SMARTCORE_FAGHIH_BFF_MIGRATION_CONNECTION_STRING', ''),
                'Bff__ExternalOrigin':faghih_external_origin,
                'Bff__IdentityOrigin':identity_origin()+'/',
                'Bff__ClientKey':env['Bff__ClientKey'],
                'Bff__ReceiptKey':env['Bff__ReceiptKey'],
                'Bff__SessionMacKey':base64.b64encode(secrets.token_bytes(32)).decode(),
                'Bff__SessionMaterialKey':base64.b64encode(secrets.token_bytes(32)).decode(),
                'Bff__AccountsEnabled':'true',
                'Bff__BusinessReadEnabled':'true' if os.environ.get('SMARTCORE_BUSINESS_E2E') == 'yes' else 'false',
                'Bff__BusinessInvitationAcceptanceEnabled':'true' if os.environ.get('SMARTCORE_BUSINESS_E2E') == 'yes' else 'false',
                'Bff__BusinessInvitationIssuanceEnabled':'true' if os.environ.get('SMARTCORE_BUSINESS_E2E') == 'yes' else 'false',
                'Bff__BusinessOrigin':business_origin,
                'Bff__BusinessServiceKey':env['Bff__BusinessServiceKey'],
                'Bff__RegistrationEnabled':'false',
                'Bff__RecoveryEnabled':'false',
                'Bff__DataProtection__KeyRing':str(faghih_ring),
                'Bff__DataProtection__CertificatePath':str(directory/'wrap.pfx'),
                'Bff__DataProtection__CertificatePassword':password,
            })
            if not faghih_env['ConnectionStrings__BffMigration']:
                raise AssertionError('A dedicated Faghih BFF migration connection is required.')
            subprocess.run([dotnet,assembly,'--migrate'],env=faghih_env,check=True,
                stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL)
            for port in faghih_bff_port_values:
                process = subprocess.Popen([dotnet,assembly],env=process_environment({
                    **faghih_env,
                    'ASPNETCORE_URLS':f'http://127.0.0.1:{port};https://127.0.0.1:{port+100}',
                    'Kestrel__Certificates__Default__Path':str(directory/'tls.pfx'),
                    'Kestrel__Certificates__Default__Password':password,
                }),stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL)
                processes.append(process)
                for _ in range(200):
                    assert process.poll() is None,'Faghih BFF host exited before readiness'
                    try:
                        if opener.open(f'http://127.0.0.1:{port}/health/ready',timeout=1).status==204:break
                    except OSError:pass
                    time.sleep(.1)
                else:raise AssertionError('Faghih BFF readiness timed out')
                print(f'HEALTH PASS: Faghih BFF {port} /health/ready HTTP 204 (Testing).')
        ingress = subprocess.Popen(['node',str(root/'deploy/development/https-ingress.mjs')],env=process_environment({
            'SMARTCORE_INGRESS_ENVIRONMENT':'Testing','SMARTCORE_INGRESS_ORIGIN':araz_external_origin,
            'SMARTCORE_INGRESS_BIND_HOST':loopback_bind_host(araz_host()),
            'SMARTCORE_NEXT_ORIGIN':f'http://127.0.0.1:{identity_web_port()}',
            'SMARTCORE_TLS_KEY':str(directory/'tls.key'),'SMARTCORE_TLS_CERT':str(directory/'tls.crt'),
            'SMARTCORE_BFF_ORIGINS':','.join(f'http://127.0.0.1:{port}' for port in bff_ports),
            'SMARTCORE_ARAZ_WEB_ENABLED':'true' if os.environ.get('SMARTCORE_BROWSER_E2E')=='yes' else 'false'}),stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL)
        processes.append(ingress)
        if dual_frontend:
            faghih_root=root.parent/'faghihyar'
            static_process=subprocess.Popen(['node',str(faghih_root/'scripts/dev.mjs')],cwd=faghih_root,
                env=process_environment({'HOST':'127.0.0.1','PORT':str(faghih_frontend_port()),'BFF_ENABLED':'true'}),
                stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL)
            processes.append(static_process)
            faghih_ingress=subprocess.Popen(['node',str(root/'deploy/development/https-ingress.mjs')],env=process_environment({
                'SMARTCORE_INGRESS_ENVIRONMENT':'Testing',
                'SMARTCORE_INGRESS_ORIGIN':faghih_external_origin,
                'SMARTCORE_INGRESS_BIND_HOST':loopback_bind_host(faghih_host()),
                'SMARTCORE_NEXT_ORIGIN':f'http://127.0.0.1:{faghih_frontend_port()}',
                'SMARTCORE_TLS_KEY':str(directory/'tls.key'),
                'SMARTCORE_TLS_CERT':str(directory/'tls.crt'),
                'SMARTCORE_BFF_ORIGINS':','.join(f'http://127.0.0.1:{port}' for port in faghih_bff_port_values),
                'SMARTCORE_ARAZ_WEB_ENABLED':'false',
            }),stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL)
            processes.append(faghih_ingress)
        tls = urllib.request.build_opener(urllib.request.ProxyHandler({}),urllib.request.HTTPSHandler(context=ssl.create_default_context(cafile=str(directory/'tls.crt'))))
        for _ in range(100):
            assert ingress.poll() is None, 'HTTPS ingress exited before readiness'
            try:
                tls.open(araz_external_origin+'/bff/register',timeout=1)
            except urllib.error.HTTPError as error:
                if error.code == 405: break
            except OSError: pass
            time.sleep(.1)
        else: raise AssertionError('HTTPS ingress readiness timed out')
        if dual_frontend:
            for _ in range(100):
                assert static_process.poll() is None,'Faghih static shell exited before readiness'
                assert faghih_ingress.poll() is None,'Faghih HTTPS ingress exited before readiness'
                try:
                    if tls.open(faghih_external_origin+'/health/ready',timeout=1).status==204:break
                except OSError:pass
                time.sleep(.1)
            else:raise AssertionError('Faghih HTTPS ingress readiness timed out')
            config=json.loads(tls.open(faghih_external_origin+'/app-config.json',timeout=5).read())
            assert config=={'bffEnabled':True,'bffBasePath':'/bff'}
            print('HEALTH PASS: Faghih HTTPS ingress and BFF-enabled shell are ready on a separate loopback origin.')
        if os.environ.get('SMARTCORE_BROWSER_E2E')=='yes':
            page = tls.open(araz_external_origin+'/', timeout=5).read().decode('utf-8')
            assert '<html lang="fa" dir="rtl">' in page, 'HTTPS ingress did not serve the configured Araz web root.'
            next_process=subprocess.Popen(['node',str(root/'web/identity/node_modules/next/dist/bin/next'),'start','--hostname','127.0.0.1','--port',str(identity_web_port())],cwd=root/'web/identity',env=process_environment(),stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL)
            processes.append(next_process)
            for _ in range(100):
                assert next_process.poll() is None,'Next exited before browser acceptance'
                try:
                    if opener.open(f'http://127.0.0.1:{identity_web_port()}/en',timeout=1).status==200:break
                except OSError:pass
                time.sleep(.1)
            else:raise AssertionError('Next readiness timed out')
        checks=runpy.run_path(str(root/('scripts/bff-recovery-checks.py' if b3 else 'scripts/bff-registration-checks.py' if b2 else 'scripts/bff-account-checks.py')))['recovery_checks' if b3 else 'registration_checks' if b2 else 'account_checks']
        if b2:
            checks(root,tls,opener,env,identity_env,dotnet,validate_response,contract,identity_process,growth_control)
        else:
            checks(root,tls,opener,env,identity_env,dotnet,validate_response,contract,identity_process,business_control)
    finally:
        diagnostic_failure = sys.exc_info()[0] is not None
        for process in processes:
            if process.poll() is None:
                process.terminate()
        for process in processes:
            if process.poll() is None:
                try: process.wait(timeout=10)
                except subprocess.TimeoutExpired: process.kill(); process.wait(timeout=5)
        growth_log.close()
        bff_log.close()
        if diagnostic_failure:
            for label, path, prefix in (
                ('Growth', growth_log_path, 'Growth event receiver unavailable ('),
                ('BFF', bff_log_path, 'Growth platform referral upstream '),
            ):
                if path.exists():
                    for line in path.read_text(encoding='utf-8', errors='replace').splitlines():
                        if prefix in line:
                            print(f'SAFE DIAGNOSTIC {label}: {line}')
        if business_role:
            cleanup = subprocess.run(
                ['node',str(root.parent/'SmartCoreBusiness/tests/businessAccountFixture.js')],
                input=json.dumps({'action':'cleanup','adminConnection':os.environ['SMARTCORE_BUSINESS_ADMIN_DATABASE_URL'],
                                  'role':business_role,'businessIds':[]}),
                text=True,capture_output=True,timeout=30,
            )
            assert cleanup.returncode == 0, 'Could not remove the disposable Business database login.'
