"""Private B2 HTTP/Chromium acceptance. All proof/inbox/DB seams remain outside ingress."""
from http.cookies import SimpleCookie
from datetime import datetime, timezone
import json
import os
from pathlib import Path
import secrets
import subprocess
import time
import urllib.error
import urllib.request
from bff_test_ports import araz_origin, identity_origin


def registration_checks(root,tls,private,env,identity_env,dotnet,validate_response,contract,identity_process,growth_control=None):
    origin=araz_origin()
    def fixture(contact,action='Inspect'):
        value={'Connection':env['ConnectionStrings__Bff'],'MacKey':identity_env['Identity__MacKey'],
               'MaterialKey':identity_env['Identity__MaterialKey'],'Action':action,'Contact':contact}
        child=subprocess.run([dotnet,str(root/'tests/SmartCore.Identity.Tests/bin/Release/net10.0/SmartCore.Identity.Tests.dll'),'--browser-registration-fixture'],
            input=json.dumps(value)+'\n',capture_output=True,text=True,timeout=30,env={**os.environ,'SMARTCORE_TEST_ALLOW_RESET':'yes'})
        assert child.returncode==0,'Private registration fixture failed'
        return json.loads(child.stdout.strip().splitlines()[-1])
    def inbox(contact,setup=False):
        row=fixture(contact);path='/dev/setup-inbox/'+row['Setup'] if setup else '/dev/inbox/'+row['Verification']
        request=urllib.request.Request(identity_origin()+path,headers={'X-Dev-Inbox-Key':identity_env['Identity__DevInboxKey']})
        with private.open(request,timeout=10) as response:return json.loads(response.read())['code']
    class Browser:
        def __init__(self):self.cookies={};self.token=None
        def request(self,path,body=None,overrides=None,raw=None):
            headers={'Content-Type':'application/json','Origin':origin,'Sec-Fetch-Site':'same-origin',
                'Cookie':'; '.join(k+'='+v for k,v in self.cookies.items())}
            if self.token:headers['X-CSRF-Token']=self.token
            headers.update(overrides or {})
            request=urllib.request.Request(origin+path,data=raw if raw is not None else None if body is None else json.dumps(body).encode(),
                headers=headers,method='GET' if body is None and raw is None else 'POST')
            try:response=tls.open(request,timeout=30)
            except urllib.error.HTTPError as failure:response=failure
            wire=response.read();data=json.loads(wire) if wire else None
            validate_response(contract,path,request.method,response.status,data,{k:response.headers.get_all(k) for k in response.headers.keys()})
            assert not any(k.encode() in wire for k in ('bindingSecret','verificationSessionId','setupChallengeId','registrationId','personId','accessToken','refreshToken'))
            for field in response.headers.get_all('Set-Cookie',[]):
                parsed=SimpleCookie();parsed.load(field)
                for key,cookie in parsed.items():
                    if cookie.value:self.cookies[key]=cookie.value
                    else:self.cookies.pop(key,None)
            return response.status,data
        def csrf(self):
            status,data=self.request('/bff/csrf');assert status==200;self.token=data['requestToken']
    def start(browser,contact,flow=None,password='private browser registration password'):
        field='mobile' if contact.startswith('+') else 'email'
        body={'flowId':flow or secrets.token_urlsafe(32),'username':'b2'+secrets.token_hex(8),field:contact,'password':password,'displayName':'B2 fixture'}
        status,data=browser.request('/bff/register',body);assert status==202
        assert '__Host-smartcore-session' not in browser.cookies
        return body,data
    def growth_delivery(contact):
        return fixture(contact,'GrowthDelivery')
    def wait_growth_delivery(contact,referral_count):
        state=None
        for _ in range(200):
            state=growth_delivery(contact)
            if (state['AttributionCount'] and state['AttributionSettled']==state['AttributionCount']
                and state['ReferralCount']==referral_count
                and state['ReferralSettled']==referral_count):
                return state
            time.sleep(.1)
        summary={key:state[key] for key in ('AttributionCount','AttributionSettled',
            'ReferralCount','ReferralSettled','AttributionFailed','ReferralFailed')}
        raise AssertionError('Identity Growth outbox did not reach its expected terminal state: '
            +json.dumps(summary,sort_keys=True))
    def register_fixture(contact,token=None):
        browser=Browser();browser.csrf()
        field='mobile' if contact.startswith('+') else 'email'
        body={'flowId':secrets.token_urlsafe(32),field:contact,
            'username':'ref'+secrets.token_hex(8),
            'password':'private referral fallback registration password','displayName':'G10 fallback fixture'}
        if token is not None:body['platformReferralToken']=token
        status,_=browser.request('/bff/register',body);assert status==202
        code=inbox(contact)
        proof={'flowId':body['flowId'],'code':code}
        status,data=browser.request('/bff/register/verify',proof)
        assert status==200 and data in ({'status':'PendingCredential'},{'status':'Ready'})
        for _ in range(4):
            if data=={'status':'Ready'}:break
            time.sleep(1.1)
            status,data=browser.request('/bff/register/verify',proof)
            assert status==200 and data in ({'status':'PendingCredential'},{'status':'Ready'})
        assert data=={'status':'Ready'},'Registration worker did not complete the real BFF registration.'
        return body['password']
    def assert_attribution(person_id,referrer_id,expect_absent=False,competing_referrer_id=None):
        command=[os.environ.get('SMARTCORE_NODE','node'),
            str(Path(os.environ['SMARTCORE_GROWTH_HOST_CWD'])/'scripts/assertPlatformReferralAttribution.js')]
        child=subprocess.run(command,env={**os.environ,
            'GROWTH_TEST_ADMIN_URL':os.environ['SMARTCORE_GROWTH_TEST_ADMIN_URL'],
            'EXPECTED_PERSON_ID':person_id,
            'EXPECTED_REFERRER_ID':referrer_id or '',
            'EXPECTED_COMPETING_REFERRER_ID':competing_referrer_id or '',
            'EXPECTED_PLATFORM_ID':'11111111-1111-4111-8111-111111111111',
            'EXPECT_NO_PLATFORM_ATTRIBUTION':'true' if expect_absent else 'false'},
            capture_output=True,text=True,timeout=30)
        assert child.returncode==0,(
            'Growth PostgreSQL attribution evidence did not match the BFF registration outcome: '
            + child.stderr.strip()
        )
        if child.stdout.strip():print(child.stdout.strip())
    def set_referral_expiry(invitation_id,offset_seconds):
        command=[os.environ.get('SMARTCORE_NODE','node'),
            str(Path(os.environ['SMARTCORE_GROWTH_HOST_CWD'])/'scripts/setPlatformReferralExpiry.js')]
        child=subprocess.run(command,env={**os.environ,
            'GROWTH_TEST_ADMIN_URL':os.environ['SMARTCORE_GROWTH_TEST_ADMIN_URL'],
            'REFERRAL_INVITATION_ID':invitation_id,
            'REFERRAL_EXPIRY_OFFSET_SECONDS':str(offset_seconds)},
            capture_output=True,text=True,timeout=30)
        assert child.returncode==0,'Isolated referral expiry fixture update failed.'
        return json.loads(child.stdout)['expiresAt']
    def growth_referrer(contact):
        state=wait_growth_delivery(contact,0)
        return state['PersonId']
    def growth_browser_acceptance():
        assert growth_control is not None,'Growth browser acceptance requires the private Growth receiver.'
        identity_assembly=str(root/'src/SmartCore.Identity.Api/bin/Release/net10.0/SmartCore.Identity.Api.dll')
        growth_identity_env={**identity_env,'Identity__WorkerEnabled':'true'}
        identity=subprocess.Popen([dotnet,identity_assembly],env=growth_identity_env,
            stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL)
        try:
            for _ in range(100):
                assert identity.poll() is None,'Private referral Identity exited before readiness'
                try:
                    if private.open(identity_origin()+'/health/ready',timeout=1).status==200:break
                except OSError:pass
                time.sleep(.1)
            else:raise AssertionError('Private referral Identity readiness timed out')

            referrer_mobile='+989'+f'{secrets.randbelow(1_000_000_000):09d}'
            referrer_password='private referral referrer browser password'
            referrer=Browser();referrer.csrf()
            referrer_body,_=start(referrer,referrer_mobile,password=referrer_password)
            referrer_code=inbox(referrer_mobile)
            referrer_proof={'flowId':referrer_body['flowId'],'code':referrer_code}
            assert referrer.request('/bff/register/verify',referrer_proof)==(200,{'status':'PendingCredential'})
            for _ in range(4):
                time.sleep(1.1)
                status,data=referrer.request('/bff/register/verify',referrer_proof)
                assert status==200 and data in ({'status':'PendingCredential'},{'status':'Ready'})
                if data=={'status':'Ready'}:break
            assert data=={'status':'Ready'},'Referrer did not reach Ready through the registration worker.'
            referrer_state=wait_growth_delivery(referrer_mobile,0)
            referrer_id=referrer_state['PersonId']
            assert_attribution(referrer_id,None,expect_absent=True)

            second_referrer_mobile='+989'+f'{secrets.randbelow(1_000_000_000):09d}'
            second_referrer_password=register_fixture(second_referrer_mobile)
            second_referrer_id=growth_referrer(second_referrer_mobile)
            invited_mobile='+989'+f'{secrets.randbelow(1_000_000_000):09d}'
            invited_password='private referral invitee browser password'
            expired_mobile='+989'+f'{secrets.randbelow(1_000_000_000):09d}'
            delayed_mobile='+989'+f'{secrets.randbelow(1_000_000_000):09d}'
            child=subprocess.Popen(
                ['node',str(root/'web/identity/e2e/platform-referral.mjs')],
                stdin=subprocess.PIPE,stdout=subprocess.PIPE,stderr=subprocess.DEVNULL,
                text=True,env=os.environ.copy(),
            )
            child.stdin.write(json.dumps({
                'referrerMobile':referrer_mobile,
                'referrerPassword':referrer_password,
                'secondReferrerMobile':second_referrer_mobile,
                'secondReferrerPassword':second_referrer_password,
                'invitedMobile':invited_mobile,
                'invitedPassword':invited_password,
                'expiredMobile':expired_mobile,
                'delayedMobile':delayed_mobile,
                'tlsCertificatePath':env['SMARTCORE_ACCOUNT_TLS_CERT'],
            })+'\n')
            child.stdin.flush()
            issued=None;invited_person_id=None;delayed_expiry=None
            try:
                for line in child.stdout:
                    event=json.loads(line)
                    if event.get('event')=='issued':
                        issued=event
                        set_referral_expiry(issued['expiredInvitationId'],-1)
                        child.stdin.write(json.dumps({'event':'issued-ready'})+'\n')
                        child.stdin.flush()
                    elif event.get('event')=='started-primary':
                        child.stdin.write(json.dumps({'code':inbox(invited_mobile)})+'\n')
                        child.stdin.flush()
                    elif event.get('event')=='primary-ready':
                        state=wait_growth_delivery(invited_mobile,2)
                        assert state['ReferralSettled']==2 and state['ReferralFailed']==0
                        assert_attribution(state['PersonId'],referrer_id,
                            competing_referrer_id=second_referrer_id)
                        print('G10 sequential competing referrals PASS: first Growth acceptance remains primary; the later BFF acceptance is conflict evidence.')
                        child.stdin.write(json.dumps({'continue':True})+'\n')
                        child.stdin.flush()
                    elif event.get('event')=='started-expired':
                        child.stdin.write(json.dumps({'code':inbox(expired_mobile)})+'\n')
                        child.stdin.flush()
                    elif event.get('event')=='expired-ready':
                        state=wait_growth_delivery(expired_mobile,1)
                        assert state['ReferralSettled']==1 and state['ReferralFailed']==1
                        assert state['ReferralRecoveryNeeded'] and state['ReferralLastError']=='HttpPermanent'
                        assert_attribution(state['PersonId'],None,expect_absent=True)
                        print('G10 expired-before-resolve PASS: BFF resolved invalid after expiry; real registration reached Ready with no attribution.')
                        child.stdin.write(json.dumps({'continue':True})+'\n')
                        child.stdin.flush()
                    elif event.get('event')=='started-delayed':
                        growth_control['stop']()
                        delayed_expiry=set_referral_expiry(issued['delayedInvitationId'],12)
                        child.stdin.write(json.dumps({'code':inbox(delayed_mobile)})+'\n')
                        child.stdin.flush()
                    elif event.get('event')=='delayed-ready':
                        state=growth_delivery(delayed_mobile)
                        assert state['ReferralCount']==1 and state['ReferralDeliveredAt'] is None
                        assert state['ReferralAcceptedAt'] is not None
                        accepted_at=datetime.fromisoformat(state['ReferralAcceptedAt'].replace('Z','+00:00'))
                        expires_at=datetime.fromisoformat(delayed_expiry.replace('Z','+00:00'))
                        assert accepted_at < expires_at
                        remaining=max(0,(expires_at-datetime.now(timezone.utc)).total_seconds()+1)
                        time.sleep(remaining)
                        growth_control['process']=growth_control['start']()
                        child.stdin.write(json.dumps({'resume':True})+'\n')
                        child.stdin.flush()
                    elif event.get('event')=='delayed-passed':
                        state=wait_growth_delivery(delayed_mobile,1)
                        assert state['ReferralSettled']==1 and state['ReferralFailed']==0
                        assert state['ReferralDeliveredAt'] is not None
                        delivered_at=datetime.fromisoformat(state['ReferralDeliveredAt'].replace('Z','+00:00'))
                        accepted_at=datetime.fromisoformat(state['ReferralAcceptedAt'].replace('Z','+00:00'))
                        expires_at=datetime.fromisoformat(delayed_expiry.replace('Z','+00:00'))
                        assert delivered_at > expires_at
                        assert accepted_at < expires_at
                        assert_attribution(state['PersonId'],referrer_id)
                        print('G10 delayed-outbox PASS: acceptance timestamp precedes expiry although Growth delivery followed expiry.')
                    elif event.get('event')=='passed':
                        invited_person_id=True
                        break
                    else:
                        raise AssertionError('Araz Chromium platform-referral acceptance failed at '
                            +str(event.get('stage','unknown'))+': '
                            +str(event.get('reason','no safe diagnostic was provided')))
                assert child.wait(timeout=10)==0,'Araz Chromium platform-referral acceptance failed.'
            finally:
                if child.poll() is None:child.terminate();child.wait(timeout=10)
            assert issued and invited_person_id
            print('G10 Araz Chromium PASS: HTTPS BFF issue/resolve/revoke, real OTP registration, and competing referral evidence in Growth PostgreSQL.')

            for token in ('A'*43,issued['revokedToken']):
                contact='+989'+f'{secrets.randbelow(1_000_000_000):09d}'
                register_fixture(contact,token)
                state=wait_growth_delivery(contact,1)
                assert state['ReferralSettled']==1
                assert_attribution(state['PersonId'],None,expect_absent=True)
            print('G10 fallback PASS: malformed-state and revoked referral proofs do not block Ready registration or create attribution.')

            retry_mobile='+989'+f'{secrets.randbelow(1_000_000_000):09d}'
            growth_control['stop']()
            register_fixture(retry_mobile,issued['retryToken'])
            failed=None
            for _ in range(200):
                failed=growth_delivery(retry_mobile)
                if failed['AttributionFailed']>0 and failed['ReferralFailed']>0:break
                time.sleep(.1)
            assert failed and failed['AttributionFailed']>0 and failed['ReferralFailed']>0
            growth_control['process']=growth_control['start']()
            state=wait_growth_delivery(retry_mobile,1)
            assert_attribution(state['PersonId'],referrer_id)
            print('G10 outage/recovery PASS: a committed Identity outbox stayed retryable through Growth unavailability and recovered after receiver restart.')
        finally:
            identity.terminate()
            identity.wait(timeout=10)
    browser=Browser();browser.csrf();email=secrets.token_hex(12)+'@example.test'
    body,first=start(browser,email);code=inbox(email);before=fixture(email)
    assert browser.request('/bff/register',body)==(202,first) # Lost-response explicit replay, no lifetime extension.
    assert fixture(email)['Deliveries']==before['Deliveries']==1
    assert browser.request('/bff/register',{**body,'password':'different registration password'})[0]==409
    proof={'flowId':body['flowId'],'code':code}
    # Transport/schema failures cannot reach Identity or consume proof budget.
    assert browser.request('/bff/register/verify',proof,{'Origin':'https://foreign.invalid'})[0]==403
    assert browser.request('/bff/register/verify',proof,{'Content-Type':'text/plain'})[0]==415
    assert browser.request('/bff/register/verify',raw=b'x'*16385,overrides={'Content-Type':'text/plain'})[0]==413
    assert browser.request('/bff/register/verify',{**proof,'personId':'forbidden'})[0]==400
    assert browser.request('/bff/register/verify',{**proof,'flowId':secrets.token_urlsafe(32)})[1]['code']=='REGISTRATION_FLOW_EXPIRED'
    assert fixture(email)['Attempts']==0
    cookie=browser.cookies['__Host-smartcore-registration'];browser.cookies['__Host-smartcore-registration']='A'*64
    assert browser.request('/bff/register/verify',proof)[1]['code']=='REGISTRATION_FLOW_EXPIRED'
    browser.cookies['__Host-smartcore-registration']=cookie
    assert browser.request('/bff/register/resend',{'flowId':body['flowId']})[0]==202
    assert inbox(email)==code and fixture(email)['Deliveries']==1 # Cooldown remains authoritative.
    fixture(email,'AllowResend');assert browser.request('/bff/register/resend',{'flowId':body['flowId']})[0]==202
    replacement=inbox(email)
    # Random resend could coincidentally equal old code; wrong proof is deterministic.
    wrong='000000' if replacement!='000000' else '999999'
    assert browser.request('/bff/register/verify',{**proof,'code':wrong})[1]['code']=='VERIFICATION_FAILED'
    proof['code']=replacement
    assert browser.request('/bff/register/verify',proof)==(200,{'status':'PendingCredential'})
    assert '__Host-smartcore-session' not in browser.cookies
    pending_login=Browser();pending_login.csrf()
    assert pending_login.request('/bff/login',{'email':email,'password':body['password']})[0]==401
    assert '__Host-smartcore-session' not in pending_login.cookies
    fixture(email,'Provision');assert browser.request('/bff/register/verify',proof)==(200,{'status':'Ready'})
    # Existing contact has identical start shape; only proof can reveal sign-in/setup next action.
    peer=Browser();peer.csrf();existing,pending=start(peer,email)
    assert set(first)==set(pending) and first['status']==pending['status']
    assert peer.request('/bff/register/verify',{'flowId':existing['flowId'],'code':inbox(email)})==(200,{'status':'SignInRequired'})
    # Shared cookie changed in another tab must fail closed against the tab's correlation ID.
    browser.cookies['__Host-smartcore-registration']=peer.cookies['__Host-smartcore-registration']
    assert browser.request('/bff/register/verify',proof)[1]['code']=='REGISTRATION_FLOW_EXPIRED'
    # Contact hour budget returns the real 3600-second retry; transport windows remain 60.
    for _ in range(3):start(peer,email)
    limit={'flowId':secrets.token_urlsafe(32),'username':'b2'+secrets.token_hex(8),'email':email,'password':body['password'],'displayName':'B2 fixture'}
    status,data=peer.request('/bff/register',limit);assert status==429 and data['retryAfterSeconds']==3600
    # Distinct setup code/candidate recovers a genuinely unfinished registration.
    setup_email=secrets.token_hex(12)+'@example.test';fixture(setup_email,'SeedPending')
    setup_browser=Browser();setup_browser.csrf();setup_body,_=start(setup_browser,setup_email)
    original=inbox(setup_email);setup_proof={'flowId':setup_body['flowId'],'code':original}
    assert setup_browser.request('/bff/register/verify',setup_proof)==(200,{'status':'SetupRequired'})
    status,setup_result=setup_browser.request('/bff/register/setup',setup_proof);assert status==202
    assert setup_browser.request('/bff/register/setup',setup_proof)==(202,setup_result)
    setup_code=inbox(setup_email,True);assert setup_code!=original
    completion={'flowId':setup_body['flowId'],'code':setup_code,'newPassword':'new browser setup password'}
    status,data=setup_browser.request('/bff/register/complete',completion)
    assert status==200 and data=={'status':'Ready','credentialOutcome':'CandidateSelected'}
    assert setup_browser.request('/bff/register/complete',completion)==(200,data)
    assert setup_browser.request('/bff/register/complete',{**completion,'newPassword':'changed browser setup password'})[0]==409
    assert '__Host-smartcore-session' not in setup_browser.cookies
    # A winner installed between setup and completion remains authoritative.
    winner_email=secrets.token_hex(12)+'@example.test';fixture(winner_email,'SeedPending')
    winner_browser=Browser();winner_browser.csrf();winner_body,_=start(winner_browser,winner_email)
    winner_proof={'flowId':winner_body['flowId'],'code':inbox(winner_email)}
    assert winner_browser.request('/bff/register/verify',winner_proof)[1]['status']=='SetupRequired'
    assert winner_browser.request('/bff/register/setup',winner_proof)[0]==202
    winner_code=inbox(winner_email,True);fixture(winner_email,'ProvisionOriginal')
    candidate={'flowId':winner_body['flowId'],'code':winner_code,'newPassword':'losing setup candidate password'}
    assert winner_browser.request('/bff/register/complete',candidate)==(200,{'status':'Ready','credentialOutcome':'ExistingWinner'})
    assert '__Host-smartcore-session' not in winner_browser.cookies
    assert winner_browser.request('/bff/login',{'email':winner_email,'password':candidate['newPassword']})[0]==401
    assert winner_browser.request('/bff/login',{'email':winner_email,'password':'private abandoned registration password'})[0]==200
    winner_browser.csrf();assert winner_browser.request('/bff/logout',{})[0]==204
    # Expired proof receives a generic failure, with no session creation.
    expired_email=secrets.token_hex(12)+'@example.test';expired=Browser();expired.csrf();expired_body,_=start(expired,expired_email)
    expired_code=inbox(expired_email);fixture(expired_email,'Expire')
    assert expired.request('/bff/register/verify',{'flowId':expired_body['flowId'],'code':expired_code})[1]['code']=='VERIFICATION_FAILED'
    # Isolate a mobile credential journey from this suite's transport limiter.
    identity_process.terminate();identity_process.wait(timeout=10)
    mobile_identity=subprocess.Popen(
        [dotnet,str(root/'src/SmartCore.Identity.Api/bin/Release/net10.0/SmartCore.Identity.Api.dll')],
        env=identity_env,stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL,
    )
    try:
        for _ in range(100):
            assert mobile_identity.poll() is None,'Private mobile Identity exited'
            try:
                if private.open(identity_origin()+'/health/ready',timeout=1).status==200:break
            except OSError:pass
            time.sleep(.1)
        else:raise AssertionError('Private mobile Identity readiness timed out')
        mobile='+989'+f'{secrets.randbelow(1_000_000_000):09d}'
        mobile_browser=Browser();mobile_browser.csrf()
        mobile_body,_=start(mobile_browser,mobile)
        mobile_proof={'flowId':mobile_body['flowId'],'code':inbox(mobile)}
        assert mobile_browser.request('/bff/register/verify',mobile_proof)==(200,{'status':'PendingCredential'})
        pending_mobile=Browser();pending_mobile.csrf()
        status,_=pending_mobile.request('/bff/login',{'mobile':mobile,'password':mobile_body['password']})
        assert status==401 and '__Host-smartcore-session' not in pending_mobile.cookies
        fixture(mobile,'Provision')
        assert mobile_browser.request('/bff/register/verify',mobile_proof)==(200,{'status':'Ready'})
        mobile_login=Browser();mobile_login.csrf()
        status,data=mobile_login.request('/bff/login',{'mobile':mobile,'password':mobile_body['password']})
        assert status==200 and data['person']['mobile']==mobile
        mobile_login.csrf()
        assert mobile_login.request('/bff/me',{})[0]==200
        old_mobile_session=mobile_login.cookies['__Host-smartcore-session']
        assert mobile_login.request('/bff/logout',{})[0]==204
        mobile_login.cookies['__Host-smartcore-session']=old_mobile_session
        mobile_login.csrf()
        assert mobile_login.request('/bff/me',{})[0]==401
        print('B2 MOBILE HTTP PASS: verified mobile OTP reaches PendingCredential; pending mobile login creates no BFF session; Ready mobile+password login, /me, logout and old-cookie rejection pass. Development inbox only; no SMS sent.')
    finally:
        mobile_identity.terminate();mobile_identity.wait(timeout=10)
    print('B2 HTTP PASS: real TLS/two-host encrypted context, strict DTOs/guard no-dispatch budgets, lost-start replay, resend, wrong/expired OTP, proof-gated existence outcomes, cross-tab flow binding, 3600-second contact cooldown, setup/candidate completion and replay, no automatic authentication.')
    if os.environ.get('SMARTCORE_BROWSER_E2E')=='yes':
        # The HTTP negative fixtures intentionally use the real 30/minute limiter.
        # Restart only our private Identity process between independent suites; do
        # not make Chromium inherit the HTTP suite's consumed transport budget.
        identity_process.terminate();identity_process.wait(timeout=10)
        isolated_identity=subprocess.Popen([dotnet,str(root/'src/SmartCore.Identity.Api/bin/Release/net10.0/SmartCore.Identity.Api.dll')],env=identity_env,stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL)
        for _ in range(100):
            assert isolated_identity.poll() is None,'Private Chromium Identity exited'
            try:
                if private.open(identity_origin()+'/health/ready',timeout=1).status==200:break
            except OSError:pass
            time.sleep(.1)
        else:
            isolated_identity.terminate();isolated_identity.wait(timeout=10)
            raise AssertionError('Private Chromium Identity readiness timed out')
        contact=secrets.token_hex(12)+'@example.test'
        child=subprocess.Popen(['node',str(root/'web/identity/e2e/registration.mjs')],stdin=subprocess.PIPE,stdout=subprocess.PIPE,stderr=subprocess.DEVNULL,text=True)
        try:
            child.stdin.write(json.dumps({'email':contact,'password':'private Chromium registration password','tlsCertificatePath':env['SMARTCORE_ACCOUNT_TLS_CERT']})+'\n');child.stdin.flush()
            # Private pipe requests, never a browser-exposed dev inbox or operator key.
            for line in child.stdout:
                event=json.loads(line)
                if event.get('event')=='started':reply={'code':inbox(contact)}
                elif event.get('event')=='provision':fixture(contact,'Provision');reply={}
                elif event.get('event')=='passed':print('B2 CHROMIUM PASS: fa/en registration, localized OTP, pending/Ready, explicit independent login, private storage and CSP.');break
                else:raise AssertionError('B2 Chromium failed at '+event.get('stage','unknown'))
                child.stdin.write(json.dumps(reply)+'\n');child.stdin.flush()
            assert child.wait(timeout=10)==0,'B2 Chromium failed (proof output suppressed)'
        finally:
            if child.poll() is None:child.terminate();child.wait(timeout=10)
            isolated_identity.terminate();isolated_identity.wait(timeout=10)
    if os.environ.get('SMARTCORE_DUAL_FRONTEND_E2E')=='yes':
        dual_identity=subprocess.Popen([dotnet,str(root/'src/SmartCore.Identity.Api/bin/Release/net10.0/SmartCore.Identity.Api.dll')],
            env=identity_env,stdout=subprocess.DEVNULL,stderr=subprocess.DEVNULL)
        try:
            for _ in range(100):
                assert dual_identity.poll() is None,'Private dual-frontend Identity exited'
                try:
                    if private.open(identity_origin()+'/health/ready',timeout=1).status==200:break
                except OSError:pass
                time.sleep(.1)
            else:raise AssertionError('Private dual-frontend Identity readiness timed out')
            fixture_data=json.dumps({
                'mobile':mobile,
                'password':mobile_body['password'],
                'tlsCertificatePath':env['SMARTCORE_ACCOUNT_TLS_CERT'],
            })
            browser_test=subprocess.run(
                ['node',str(root/'web/identity/e2e/dual-frontends.mjs')],
                input=fixture_data+'\n',text=True,stdout=subprocess.PIPE,stderr=subprocess.PIPE,
                timeout=120,env=os.environ.copy(),
            )
            if browser_test.returncode!=0:
                details=browser_test.stderr.splitlines()
                raise AssertionError(details[0] if details else 'Dual-frontend Chromium acceptance failed.')
            print(browser_test.stdout.strip())
        finally:
            dual_identity.terminate();dual_identity.wait(timeout=10)
    # Unknown upstream outcome preserves registration context; never reports verified/Ready.
    prior=expired.cookies.copy();identity_process.terminate();identity_process.wait(timeout=10)
    assert expired.request('/bff/register/resend',{'flowId':expired_body['flowId']})[0]==503
    assert expired.cookies==prior
    print('B2 OUTAGE PASS: private upstream outage preserves cookies and cannot claim registration success.')
    if growth_control is not None:
        growth_browser_acceptance()
