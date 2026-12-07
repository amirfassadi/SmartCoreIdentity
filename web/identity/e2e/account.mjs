// Real Chromium acceptance. No traces, screenshots, credential-bearing network logs or profile dumps.
import assert from 'node:assert/strict';
import {createHash, X509Certificate} from 'node:crypto';
import {readFile} from 'node:fs/promises';
import {chromium} from 'playwright';
import {arazOrigin} from './test-origins.mjs';
const chunks=[];for await (const chunk of process.stdin) chunks.push(chunk);
const fixture=JSON.parse(Buffer.concat(chunks).toString());
let browser;let context;
async function readBusiness(page,businessId) {
  return page.evaluate(async id=>{
    const csrfResponse=await fetch('/bff/csrf',{credentials:'same-origin'});
    const csrf=await csrfResponse.json();
    const response=await fetch('/bff/business/read',{
      method:'POST',
      credentials:'same-origin',
      headers:{'Content-Type':'application/json','X-CSRF-Token':csrf.requestToken},
      body:JSON.stringify({businessId:id}),
    });
    return {status:response.status,body:await response.json()};
  },businessId);
}
let release;let stage="load test TLS certificate";let loginStatus;let pageStatus;
try {
  const certificate=new X509Certificate(await readFile(fixture.tlsCertificatePath));
  const spki=createHash('sha256').update(certificate.publicKey.export({type:'spki',format:'der'})).digest('base64');
  stage='launch Chromium';
  browser=await chromium.launch({
    headless:true,
    ...(process.env.SMARTCORE_BROWSER_EXECUTABLE?{executablePath:process.env.SMARTCORE_BROWSER_EXECUTABLE}:{}),
    args:[`--ignore-certificate-errors-spki-list=${spki}`],
  });
  stage='create browser context';
  context=await browser.newContext({baseURL:arazOrigin,ignoreHTTPSErrors:false});
  await context.addInitScript(() => {
    window.__cspViolations=[];
    document.addEventListener('securitypolicyviolation', event => window.__cspViolations.push(event.effectiveDirective));
  });
  const page=await context.newPage();const faults=[];
  page.on('response',response=>{if(new URL(response.url()).pathname==='/bff/login')loginStatus=response.status();});
  page.on('pageerror',()=>faults.push('pageerror'));
  stage='navigate login page';
  const pageResponse=await page.goto('/en',{waitUntil:'domcontentloaded'});
  pageStatus=pageResponse?.status();
  stage='login form ready';
  await page.locator('input[name=contact]').waitFor({timeout:15000});
  stage='browser locale';
  assert(await page.evaluate(() => ['2026-01-01T12:00:00Z','2026-07-01T12:00:00Z'].every(instant =>
    new Intl.DateTimeFormat('en-GB-u-nu-latn',{timeZone:'Asia/Tehran',hour:'2-digit',minute:'2-digit',hourCycle:'h23'}).format(new Date(instant))==='15:30'
    && new Intl.DateTimeFormat('fa-IR',{calendar:'persian',numberingSystem:'arabext',timeZone:'Asia/Tehran'}).resolvedOptions().calendar==='persian')),'Browser Tehran/calendar formatting');
  stage='login form controls';
  assert.equal(await page.locator('html').getAttribute('dir'),'ltr');
  assert.equal(await page.locator('input[name=password]').getAttribute('autocomplete'),'current-password');
  await page.getByRole('button',{name:'Show password',exact:true}).click();
  assert.equal(await page.locator('input[name=password]').getAttribute('type'),'text');
  await page.getByRole('button',{name:'Hide password',exact:true}).click();
  assert.equal(await page.locator('input[name=password]').getAttribute('type'),'password');
  const form=page.locator('form');
  await form.locator('[name=contact]').fill(fixture.email);
  await form.locator('[name=password]').fill(fixture.password);
  stage='login submit';
  await form.locator('button[type=submit]').click();
  await page.getByTestId('profile').waitFor();
  if(fixture.businessId) {
    stage='authorized Business read';
    const result=await readBusiness(page,fixture.businessId);
    assert.equal(result.status,200);
    assert.equal(result.body.business.id,fixture.businessId);
    assert.equal(result.body.business.membership.personId,fixture.personId);
    assert.notEqual(result.body.business.organizationId,fixture.businessId);
    assert(!JSON.stringify(result.body).includes('accessToken'));
    assert(!JSON.stringify(result.body).includes('refreshToken'));
  }
  assert.equal(await page.evaluate(()=>window.__cspViolations.length),0,'English production hydration CSP');
  const cookies=await context.cookies();
  for (const name of ['__Host-smartcore-session']) {
    const cookie=cookies.find(value=>value.name===name);
    assert(cookie && cookie.secure && cookie.httpOnly && cookie.sameSite==='Lax' && cookie.path==='/','Session cookie attributes');
  }
  await page.getByRole('button',{name:'Overview',exact:true}).waitFor();
  assert.equal(await page.getByTestId('profile').locator('input[name=currentPassword]').isVisible(),false);
  stage='public SSR and nonce';
  const publicPage=await page.evaluate(async () => {const response=await fetch('/en',{cache:'no-store'});return {html:await response.text(),csp:response.headers.get('content-security-policy')};});
  assert(!publicPage.html.includes(fixture.email),'Public SSR must not contain private profile');
  const firstNonce=publicPage.csp.match(/nonce-([^']+)/)[1];
  const secondPage=await page.evaluate(async () => {const response=await fetch('/en',{cache:'no-store'});return response.headers.get('content-security-policy');});
  assert.notEqual(firstNonce,secondPage.match(/nonce-([^']+)/)[1]);
  assert.equal(await page.evaluate(()=>JSON.stringify({...localStorage,...sessionStorage}).includes('requestToken')),false);
  assert.equal(await page.evaluate(()=>Object.keys(localStorage).some(key=>/token|password|profile/i.test(key))),false);
  stage='second tab and RTL';
  const peer=await context.newPage();peer.on('pageerror',()=>faults.push('pageerror'));
  await peer.goto('/fa');await peer.getByTestId('profile').waitFor();
  assert.equal(await peer.locator('html').getAttribute('dir'),'rtl');
  await peer.setViewportSize({width:390,height:844});
  assert(await peer.evaluate(()=>document.documentElement.scrollWidth<=window.innerWidth),'Mobile RTL must not overflow');
  stage='delayed read and cross-tab logout';
  // Real /me read is held after response arrives; logout must discard it on the second tab.
  await peer.evaluate(() => {
    const native=window.fetch.bind(window);
    window.fetch=async (input,options) => {
      const result=await native(input,options);
      if(input==='/bff/me/action') {
        const readJson=result.json.bind(result);
        result.json=async () => {
          const payload=await readJson();window.__held=true;
          await new Promise(resolve=>{window.__releaseHeld=resolve;});
          return payload;
        };
      }
      return result;
    };
  });
  release=async () => {try {await peer.evaluate(()=>window.__releaseHeld?.());}catch {/* Context may already be gone. */}};
  await peer.getByRole('button',{name:'به‌روزرسانی وضعیت حساب',exact:true}).click();
  await peer.waitForFunction(()=>window.__held===true);
  await page.getByRole('button',{name:'Sign out',exact:true}).click();
  await page.locator('input[name=contact]').waitFor();await peer.locator('input[name=contact]').waitFor();await release();
  if(fixture.businessId) {
    stage='Business read after logout';
    const result=await readBusiness(page,fixture.businessId);
    assert.equal(result.status,401);
    assert.equal(result.body.code,'REAUTHENTICATION_REQUIRED');
  }
  await peer.waitForTimeout(300);
  assert.equal(await peer.getByTestId('profile').count(),0,'Delayed read must not resurrect logged-out profile');
  assert.equal(await page.getByTestId('profile').count(),0);
  stage='second login and locale';
  // Same owner logs in again; peer must reread authoritative session on the event.
  stage='same-owner second login';
  await page.locator('[name=contact]').fill(fixture.email);
  await page.locator('[name=password]').fill(fixture.password);
  await page.locator('form').locator('button[type=submit]').click();
  await page.getByTestId('profile').waitFor();await peer.getByTestId('profile').waitFor();
  stage='locale switch';
  await page.getByRole('link',{name:'فارسی',exact:true}).click();await page.getByTestId('profile').waitFor();
  assert.equal(await page.locator('html').getAttribute('lang'),'fa');
  await page.goto('/fa');assert.equal(new URL(page.url()).pathname,'/fa');
  await page.getByTestId('profile').waitFor();
  stage='page CSP';
  const pageCsp=await page.evaluate(()=>window.__cspViolations);
  stage='peer CSP';
  const peerCsp=await peer.evaluate(()=>window.__cspViolations);
  assert.deepEqual(pageCsp,[],'Production hydration CSP');
  assert.deepEqual(peerCsp,[],'RTL production hydration CSP');
  assert.equal(faults.length,0,'Production client runtime');
  await page.getByRole('button',{name:'خروج',exact:true}).click();await page.locator('input[name=contact]').waitFor();await peer.locator('input[name=contact]').waitFor();
  stage='storage fallback';
  // Storage-event fallback is tested in an independent browser context without BroadcastChannel.
  const fallback=await browser.newContext({baseURL:arazOrigin,ignoreHTTPSErrors:false});
  try {
    await fallback.addInitScript(()=>{Object.defineProperty(window,'BroadcastChannel',{value:undefined});});
    const one=await fallback.newPage();const two=await fallback.newPage();await one.goto('/en');
    await one.locator('[name=contact]').fill(fixture.email);await one.locator('[name=password]').fill(fixture.password);
    await one.locator('form').locator('button[type=submit]').click();await one.getByTestId('profile').waitFor();
    await two.goto('/en');await two.getByTestId('profile').waitFor();
    await one.getByRole('button',{name:'Sign out',exact:true}).click();await one.locator('input[name=contact]').waitFor();await two.locator('input[name=contact]').waitFor();
    assert.equal(await two.getByTestId('profile').count(),0,'Storage fallback clears peer');
    const stored=await one.evaluate(()=>JSON.parse(localStorage.getItem('smartcore-session-event')));
    assert.deepEqual(Object.keys(stored).sort(),['stamp','type']);assert.equal(stored.type,'logout');
  } finally {await fallback.close();}
  console.log('B1 CHROMIUM PASS: real private login; HttpOnly cookie; authorized Business read and logout rejection; public SSR isolation; production nonce CSP hydration; fa/en, RTL mobile and locale persistence; BroadcastChannel + storage fallback logout; delayed read discarded; second login rereads session. No B2/B3 claim.');
} catch (error) {
  const detail = error?.message ? String(error.message).replace(/[\r\n]+/g,' ').slice(0,500) : error?.name ?? 'unknown assertion';
  console.error(`B1 CHROMIUM FAIL at ${stage}: ${detail} (page HTTP ${pageStatus??'no response'}, login HTTP ${loginStatus??'no response'}). Credential-bearing artifacts suppressed.`);
  process.exitCode=1;
} finally {await release?.();await context?.close();await browser?.close();}
