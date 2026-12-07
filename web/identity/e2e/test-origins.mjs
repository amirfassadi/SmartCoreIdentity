const offsetValue = process.env.SMARTCORE_E2E_PORT_OFFSET ?? '0';
if (!/^[0-9]+$/.test(offsetValue) || Number(offsetValue) > 50000) {
  throw new Error('SMARTCORE_E2E_PORT_OFFSET must be an integer from 0 to 50000.');
}
const offset = Number(offsetValue);

function port(name, fallback) {
  const value = process.env[name] ?? String(fallback);
  if (!/^[0-9]+$/.test(value) || Number(value) < 1024 || Number(value) > 65535) {
    throw new Error(`${name} must be a TCP port from 1024 to 65535.`);
  }
  return Number(value);
}

function loopbackHost(name, fallback) {
  const value = process.env[name] ?? fallback;
  if (!['localhost', '127.0.0.1', '127.0.0.2'].includes(value)) {
    throw new Error(`${name} must be a loopback host.`);
  }
  return value;
}

export const arazHost = loopbackHost('SMARTCORE_ARAZ_E2E_HOST', 'localhost');
export const faghihHost = loopbackHost('SMARTCORE_FAGHIH_E2E_HOST', '127.0.0.2');
if (arazHost === faghihHost) {
  throw new Error('Araz and Faghih browser hosts must differ to isolate host-only sessions.');
}

export const arazOrigin = `https://${arazHost}:${port('SMARTCORE_ARAZ_INGRESS_E2E_PORT', 7443 + offset)}`;
export const faghihOrigin = `https://${faghihHost}:${port('SMARTCORE_FAGHIH_INGRESS_E2E_PORT', 7444 + offset)}`;
