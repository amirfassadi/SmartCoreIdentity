import assert from 'node:assert/strict';
import {createHash, randomBytes, X509Certificate} from 'node:crypto';
import {readFile} from 'node:fs/promises';
import {createInterface} from 'node:readline';
import {chromium} from 'playwright';
import {arazOrigin} from './test-origins.mjs';

const lines = createInterface({input: process.stdin, terminal: false})[Symbol.asyncIterator]();
const receive = async () => JSON.parse((await lines.next()).value);
const fixture = await receive();
const certificate = new X509Certificate(await readFile(fixture.tlsCertificatePath));
const spki = createHash('sha256')
  .update(certificate.publicKey.export({type: 'spki', format: 'der'}))
  .digest('base64');
const browser = await chromium.launch({
  headless: true,
  ...(process.env.SMARTCORE_BROWSER_EXECUTABLE
    ? {executablePath: process.env.SMARTCORE_BROWSER_EXECUTABLE} : {}),
  args: [`--ignore-certificate-errors-spki-list=${spki}`],
});
const context = await browser.newContext({baseURL: arazOrigin, ignoreHTTPSErrors: false});
const page = await context.newPage();
const pageErrors = [];
page.on('pageerror', () => pageErrors.push(true));
let stage = 'referrer-login';

async function login(mobile, password) {
  const loginResponse = page.waitForResponse(response => response.url().endsWith('/bff/login'));
  await page.locator('#mobile').fill(mobile);
  await page.locator('#password').fill(password);
  await page.locator('#login-button').click();
  const response = await loginResponse;
  if (!response.ok()) {
    const payload = await response.json().catch(() => ({}));
    throw new Error(`Login returned HTTP ${response.status()} (${payload.code ?? 'unknown'}).`);
  }
  await page.locator('#dashboard:not([hidden])').waitFor();
}

async function logout() {
  await page.locator('#logout-button').click();
  await page.locator('#login-panel:not([hidden])').waitFor();
}

async function post(path, body) {
  return page.evaluate(async ({path, body}) => {
    const csrfResponse = await fetch('/bff/csrf', {credentials: 'same-origin', cache: 'no-store'});
    if (!csrfResponse.ok) return {status: csrfResponse.status, body: null};
    const {requestToken} = await csrfResponse.json();
    const response = await fetch(path, {
      method: 'POST',
      credentials: 'same-origin',
      cache: 'no-store',
      headers: {'Content-Type': 'application/json', 'X-CSRF-Token': requestToken},
      body: JSON.stringify(body),
    });
    return {status: response.status, body: await response.json().catch(() => null)};
  }, {path, body});
}

async function issue() {
  const result = await post('/bff/platform-referrals/issue', {});
  if (result.status !== 200) {
    const code = result.body?.code ?? result.body?.error?.code ?? 'unknown';
    throw new Error(`Platform referral issue returned HTTP ${result.status} (${code}).`);
  }
  assert.equal(result.body.status, 'issued');
  assert.match(result.body.token, /^[A-Za-z0-9_-]{43}$/);
  return result.body;
}

async function register(mobile, password, token, startedEvent) {
  const flowId = randomBytes(32).toString('base64url');
  const start = await post('/bff/register', {
    flowId,
    username: 'ref' + randomBytes(8).toString('hex'),
    mobile,
    password,
    displayName: 'Araz referral acceptance fixture',
    platformReferralToken: token,
  });
  assert.equal(start.status, 202);
  process.stdout.write(JSON.stringify({event: startedEvent}) + '\n');
  const otp = await receive();
  const verify = async (code) => post('/bff/register/verify', {flowId, code});
  let ready = await verify(otp.code);
  const validate = (result) => {
    if (result.status !== 200 || !['PendingCredential', 'Ready'].includes(result.body?.status)) {
      throw new Error(`OTP verification returned HTTP ${result.status} (${result.body?.code ?? result.body?.status ?? 'unknown'}).`);
    }
  };
  validate(ready);
  for (let attempt = 0; ready.body.status !== 'Ready' && attempt < 4; attempt++) {
    await new Promise(resolve => setTimeout(resolve, 1100));
    ready = await verify(otp.code);
    validate(ready);
  }
  if (ready.body.status !== 'Ready') {
    throw new Error(`Registration worker remained ${ready.body.status} after ${4} status refreshes.`);
  }
  assert(!(await context.cookies()).some(cookie => cookie.name === '__Host-smartcore-session'));
}

try {
  await page.setViewportSize({width: 390, height: 844});
  await page.goto('/');
  await login(fixture.referrerMobile, fixture.referrerPassword);
  stage = 'authenticated-bff-referral-issuance';
  const profile = await post('/bff/me', {});
  assert.equal(profile.status, 200);
  assert.equal(Object.hasOwn(profile.body.person, 'personId'), false);

  const primary = await issue();
  const expired = await issue();
  const delayed = await issue();
  const revoked = await issue();
  const retry = await issue();

  await logout();
  stage = 'second-referrer-login';
  await login(fixture.secondReferrerMobile, fixture.secondReferrerPassword);
  const competing = await issue();
  await logout();

  process.stdout.write(JSON.stringify({
    event: 'issued',
    primaryToken: primary.token,
    expiredToken: expired.token,
    expiredInvitationId: expired.invitationId,
    delayedToken: delayed.token,
    delayedInvitationId: delayed.invitationId,
    competingToken: competing.token,
    revokedToken: revoked.token,
    retryToken: retry.token,
  }) + '\n');
  await receive();

  await login(fixture.referrerMobile, fixture.referrerPassword);
  stage = 'resolve-before-expiry';
  const primaryResolution = await post('/bff/platform-referrals/resolve', {token: primary.token});
  assert.equal(primaryResolution.status, 200);
  assert.equal(primaryResolution.body.valid, true);
  assert.equal(Date.parse(primaryResolution.body.expiresAt), Date.parse(primary.expiresAt));
  stage = 'resolve-after-expiry';
  assert.deepEqual(await post('/bff/platform-referrals/resolve', {token: expired.token}), {
    status: 200, body: {valid: false, expiresAt: null},
  });
  stage = 'resolve-invalid';
  assert.deepEqual(await post('/bff/platform-referrals/resolve', {token: 'A'.repeat(43)}), {
    status: 200, body: {valid: false, expiresAt: null},
  });
  stage = 'resolve-revoked';
  assert.equal((await post('/bff/platform-referrals/revoke', {
    invitationId: revoked.invitationId,
  })).status, 204);
  assert.deepEqual(await post('/bff/platform-referrals/resolve', {token: revoked.token}), {
    status: 200, body: {valid: false, expiresAt: null},
  });
  stage = 'resolve-delayed-valid';
  assert.equal((await post('/bff/platform-referrals/resolve', {token: delayed.token})).body.valid, true);
  await logout();

  const issuedStorage = await page.evaluate(() => JSON.stringify({...localStorage, ...sessionStorage}));
  for (const token of [primary.token, expired.token, delayed.token, competing.token, revoked.token, retry.token]) {
    assert(!issuedStorage.includes(token));
    assert(!page.url().includes(token));
  }

  stage = 'primary-referral-registration';
  await register(fixture.invitedMobile, fixture.invitedPassword, primary.token, 'started-primary');
  await login(fixture.invitedMobile, fixture.invitedPassword);
  stage = 'authenticated-competing-referral-acceptance';
  const competition = await post('/bff/platform-referrals/accept', {token: competing.token});
  assert.equal(competition.status, 200);
  assert.deepEqual(competition.body, {status: 'accepted'});
  process.stdout.write(JSON.stringify({event: 'primary-ready'}) + '\n');
  await receive();
  await logout();

  stage = 'expired-referral-independent-registration';
  await register(fixture.expiredMobile, 'private expired referral registration password',
    expired.token, 'started-expired');
  await page.locator('#login-panel:not([hidden])').waitFor();
  process.stdout.write(JSON.stringify({event: 'expired-ready'}) + '\n');
  await receive();

  stage = 'delayed-referral-registration';
  await register(fixture.delayedMobile, 'private delayed referral registration password',
    delayed.token, 'started-delayed');
  process.stdout.write(JSON.stringify({event: 'delayed-ready'}) + '\n');
  await receive();
  await login(fixture.delayedMobile, 'private delayed referral registration password');
  const profileAfter = await post('/bff/me', {});
  assert.equal(profileAfter.status, 200);
  const storage = await page.evaluate(() => JSON.stringify({...localStorage, ...sessionStorage}));
  for (const token of [primary.token, expired.token, delayed.token, competing.token, revoked.token, retry.token]) {
    assert(!storage.includes(token));
    assert(!page.url().includes(token));
  }
  assert.equal(pageErrors.length, 0);
  process.stdout.write(JSON.stringify({event: 'delayed-passed'}) + '\n');
  process.stdout.write(JSON.stringify({event: 'passed'}) + '\n');
} catch (error) {
  process.stdout.write(JSON.stringify({
    event: 'failed',
    stage,
    reason: error instanceof Error ? error.message : 'Unexpected browser acceptance failure.',
  }) + '\n');
  process.exitCode = 1;
} finally {
  await context.close();
  await browser.close();
  process.stdin.destroy();
}
