#!/usr/bin/env python3
"""Exercise the real local HTTPS stack. Never print credentials, tokens or cookies."""
import argparse
import http.cookiejar
import json
import os
from pathlib import Path
import secrets
import ssl
import subprocess
import urllib.error
import urllib.request

EXPECTED_CSP = (
    "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; "
    "img-src 'self' data: blob:; connect-src 'self'; object-src 'none'; "
    "base-uri 'none'; frame-ancestors 'none'; form-action 'self'"
)

root = Path(__file__).resolve().parents[1]
os.chdir(root)
parser = argparse.ArgumentParser()
parser.add_argument('--project', help='Compose project used when starting the stack')
parser.add_argument('--recreate', action='store_true', help='Also verify cookies and proxy DNS after backend/frontend recreation')
args = parser.parse_args()
config = {}
for line in (root / '.env').read_text().splitlines():
    if line.strip() and not line.lstrip().startswith('#'):
        key, _, value = line.partition('=')
        config[key] = value
base = 'https://localhost:' + config.get('HTTPS_PORT', '443')
http_base = 'http://localhost:' + config.get('HTTP_PORT', '80')
context = ssl.create_default_context(cafile=str(root / '.local/ca/rootCA.pem'))
jar = http.cookiejar.CookieJar()
client = urllib.request.build_opener(urllib.request.HTTPSHandler(context=context), urllib.request.HTTPCookieProcessor(jar))
compose = ['docker', 'compose'] + (['-p', args.project] if args.project else [])
def command(*arguments, data=None, extra_env=None):
    env = {**os.environ, **extra_env} if extra_env else None
    result = subprocess.run(compose + list(arguments), input=data, text=True, capture_output=True, env=env)
    if result.returncode:
        raise RuntimeError('Compose verification command failed: ' + ' '.join(arguments[:3]))
    return result.stdout.strip()
def request(path, body=None, headers=None, opener=client, method=None):
    payload = json.dumps(body).encode() if body is not None else None
    req_headers = dict(headers or {})
    if payload is not None:
        req_headers.setdefault('Content-Type', 'application/json')
    req = urllib.request.Request(base + path, data=payload, headers=req_headers, method=method)
    try:
        response = opener.open(req, timeout=15)
    except urllib.error.HTTPError as error:
        response = error
    with response:
        return response.status, response.headers, response.read()
def check(condition, description):
    if not condition:
        raise AssertionError(description)
    print('PASS:', description)
def cookie_flags(headers, name):
    values = headers.get_all('Set-Cookie') or []
    value = next((c for c in values if c.startswith(name + '=')), '').lower()
    check(bool(value) and all(flag in value for flag in ['secure', 'httponly', 'samesite=lax', 'path=/']) and 'domain=' not in value,
          name + ' has secure host-only cookie attributes')
def security_headers(headers, label):
    check(headers.get('Content-Security-Policy') == EXPECTED_CSP,
          label + ' sets Content-Security-Policy header')
    check(headers.get('X-Content-Type-Options') == 'nosniff',
          label + ' sets X-Content-Type-Options: nosniff')
    check(headers.get('Referrer-Policy') == 'no-referrer',
          label + ' sets Referrer-Policy: no-referrer')
class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, *unused):
        return None
try:
    urllib.request.build_opener(NoRedirect()).open(http_base + '/api/auth/csrf', timeout=10)
    raise AssertionError('HTTP did not redirect')
except urllib.error.HTTPError as response:
    check(response.code == 301 and response.headers['Location'] == base + '/api/auth/csrf', 'HTTP redirects to HTTPS preserving the path')
for path in ['/', '/dashboard', '/change-password']:
    status, headers, body = request(path)
    check(status == 200 and b'<div id="root">' in body, 'Trusted HTTPS serves SPA route ' + path)
    security_headers(headers, 'SPA route ' + path)
status, err_headers, _ = request('/api/not-a-real-endpoint')
check(status == 404, 'API errors do not become SPA HTML')
security_headers(err_headers, 'API error response')
check(command('exec', '-T', 'backend', 'curl', '-fsS', 'http://localhost:8080/health/live') == 'Healthy', 'API process liveness')
check(command('exec', '-T', 'backend', 'curl', '-fsS', 'http://localhost:8080/health/ready') == 'Ready', 'Runtime API can query PostgreSQL')
for service in ['backend', 'frontend']:
    cid = command('ps', '-q', service)
    bindings = subprocess.run(['docker', 'inspect', '--format', '{{json .HostConfig.PortBindings}}', cid], capture_output=True, text=True, check=True).stdout
    check(not json.loads(bindings), service + ' has no host-published port')
# An untrusted peer cannot assert HTTPS directly to the HTTP backend.
code = command('exec', '-T', 'backend', 'curl', '-s', '-o', '/dev/null', '-w', '%{http_code}',
               '-H', 'X-Forwarded-Proto: https', 'http://backend:8080/api/auth/csrf')
check(code == '500', 'Backend ignores spoofed HTTPS from an untrusted peer')
status, headers, data = request('/api/auth/csrf', headers={'X-Forwarded-Proto': 'http', 'X-Forwarded-For': '203.0.113.8'})
check(status == 200, 'nginx replaces spoofed scheme headers; CSRF endpoint succeeds')
security_headers(headers, 'API /api/auth/csrf')
cookie_flags(headers, '__Host-locatarius-csrf')
token = json.loads(data)['token']
login = {'email': config['SeedAdmin__Email'], 'password': config['SeedAdmin__Password']}
login_attempts = 0
check(request('/api/auth/login', login)[0] == 403, 'Login without CSRF is rejected')
login_attempts += 1
status, headers, data = request('/api/auth/login', login, {'X-CSRF-TOKEN': token})
login_attempts += 1
check(status == 200 and json.loads(data)['next'] == 'change_password', 'Seeded account receives restricted password-change session')
cookie_flags(headers, '__Host-locatarius')
if args.recreate:
    command('up', '-d', '--no-deps', '--force-recreate', '--wait', '--wait-timeout', '120', 'backend', 'frontend')
    login_attempts = 0
    # Docker DNS cache has a five-second TTL, and requests can briefly see old IPs.
    import time
    for attempt in range(15):
        try:
            if request('/')[0] == 200 and request('/api/auth/csrf')[0] == 200:
                break
        except (urllib.error.URLError, TimeoutError):
            pass
        time.sleep(1)
    else:
        raise AssertionError('Proxy did not recover after upstream recreation')
    print('PASS: nginx recovers after backend/frontend recreation')
    # Retain the OLD token intentionally: persistent Data Protection keys must decrypt it.
check(request('/api/auth/logout', {})[0] == 403, 'Logout without CSRF is rejected')
replay_cookie = '; '.join(c.name + '=' + c.value for c in jar)
check(request('/api/auth/logout', {}, {'X-CSRF-TOKEN': token})[0] == 200, 'Logout accepts CSRF, including after recreation')
nojar = urllib.request.build_opener(urllib.request.HTTPSHandler(context=context))
check(request('/api/auth/logout', {}, {'Cookie': replay_cookie, 'X-CSRF-TOKEN': token}, opener=nojar)[0] == 401, 'Logged-out session cannot be replayed')

# Full E2E Auth, Onboarding, RBAC & Session Revocation Lifecycle:
# 1. Seeded Admin login -> change password -> GET /api/auth/me returns role "admin".
status, _, csrf_data = request('/api/auth/csrf')
check(status == 200, 'Admin refreshes CSRF token before onboarding lifecycle')
token = json.loads(csrf_data)['token']
status, headers, data = request('/api/auth/login', login, {'X-CSRF-TOKEN': token})
login_attempts += 1
check(status == 200 and json.loads(data)['next'] == 'change_password', 'Admin login requires first-login password change')
cookie_flags(headers, '__Host-locatarius')

admin_new_password = secrets.token_hex(24)
status, headers, data = request(
    '/api/auth/change-password',
    {'newPassword': admin_new_password, 'confirmPassword': admin_new_password},
    {'X-CSRF-TOKEN': token})
check(status == 200 and json.loads(data)['next'] == 'app', 'Admin completes password change and receives full session')
cookie_flags(headers, '__Host-locatarius')

status, _, me_data = request('/api/auth/me')
admin_me = json.loads(me_data)
check(status == 200 and admin_me['role'] == 'admin' and admin_me['mustChangePassword'] is False,
      'GET /api/auth/me returns role admin after password change')

# 2. Ensure demo apartments exist for the admin, then create a resident -> 201 Created.
status, _, apt_data = request('/api/apartments')
check(status == 200, 'Admin can query /api/apartments')
apartments = json.loads(apt_data)
if not apartments:
    command('run', '--rm', '--no-deps', '-T',
            '-e', 'SeedDemoData__Enabled',
            '-e', 'SeedDemoData__Password',
            'db-migrator',
            extra_env={
                'SeedDemoData__Enabled': 'true',
                'SeedDemoData__Password': secrets.token_hex(24),
            })
    status, _, apt_data = request('/api/apartments')
    apartments = json.loads(apt_data)
check(status == 200 and len(apartments) > 0, 'Admin has an owned apartment available for resident creation')

resident_email = f'smoke.{secrets.token_hex(8)}@example.test'
resident_temp_password = secrets.token_hex(24)
status, _, res_create_data = request(
    '/api/residents',
    {
        'firstName': 'Smoke',
        'lastName': 'Resident',
        'email': resident_email,
        'apartmentId': apartments[0]['id'],
        'temporaryPassword': resident_temp_password,
        'confirmPassword': resident_temp_password,
    },
    {'X-CSRF-TOKEN': token})
created_resident = json.loads(res_create_data)
resident_id = created_resident['id']
check(status == 201 and created_resident['role'] == 'Resident' and created_resident['isActive'] is True
      and resident_temp_password.encode() not in res_create_data,
      'Admin creates resident via POST /api/residents with 201 Created')

# 3. Resident logs in with temporary password -> blocked from /api/residents (403)
#    -> completes password change -> GET /api/auth/me returns role "resident".
resident_jar = http.cookiejar.CookieJar()
resident_client = urllib.request.build_opener(
    urllib.request.HTTPSHandler(context=context),
    urllib.request.HTTPCookieProcessor(resident_jar))
status, res_csrf_headers, res_csrf_data = request('/api/auth/csrf', opener=resident_client)
check(status == 200, 'Resident obtains independent CSRF token')
cookie_flags(res_csrf_headers, '__Host-locatarius-csrf')
resident_csrf = json.loads(res_csrf_data)['token']

status, res_login_headers, res_login_data = request(
    '/api/auth/login',
    {'email': resident_email, 'password': resident_temp_password},
    {'X-CSRF-TOKEN': resident_csrf},
    opener=resident_client)
login_attempts += 1
check(status == 200 and json.loads(res_login_data)['next'] == 'change_password',
      'Resident temporary password login receives restricted password-change session')
cookie_flags(res_login_headers, '__Host-locatarius')

status, _, restricted_denied = request('/api/residents', opener=resident_client)
check(status == 403 and json.loads(restricted_denied)['error']['code'] == 'FORBIDDEN',
      'Resident with restricted password-change session is blocked from /api/residents (403)')

resident_new_password = secrets.token_hex(24)
status, res_pw_headers, res_pw_data = request(
    '/api/auth/change-password',
    {'newPassword': resident_new_password, 'confirmPassword': resident_new_password},
    {'X-CSRF-TOKEN': resident_csrf},
    opener=resident_client)
check(status == 200 and json.loads(res_pw_data)['next'] == 'app',
      'Resident completes first-login password change')
cookie_flags(res_pw_headers, '__Host-locatarius')

status, _, res_me_data = request('/api/auth/me', opener=resident_client)
resident_me = json.loads(res_me_data)
check(status == 200 and resident_me['id'] == resident_id and resident_me['role'] == 'resident'
      and resident_me['mustChangePassword'] is False,
      'GET /api/auth/me returns role resident after password change')

# 4. Resident attempts admin action (GET /api/residents) -> 403 FORBIDDEN.
status, _, admin_denied = request('/api/residents', opener=resident_client)
check(status == 403 and json.loads(admin_denied)['error']['code'] == 'FORBIDDEN',
      'Resident attempting GET /api/residents receives 403 FORBIDDEN')

# 5. Admin deactivates resident (DELETE /api/residents/{id}) -> Resident's existing
#    session cookie immediately returns 401 UNAUTHENTICATED.
status, _, _ = request(f'/api/residents/{resident_id}', headers={'X-CSRF-TOKEN': token}, method='DELETE')
check(status == 204, 'Admin deactivates resident via DELETE /api/residents/{id}')

status, _, revoked_data = request('/api/auth/me', opener=resident_client)
check(status == 401 and json.loads(revoked_data)['error']['code'] == 'UNAUTHENTICATED',
      'Deactivated resident existing session cookie immediately returns 401 UNAUTHENTICATED')

backend_logs = command('logs', '--no-color', 'backend')
check(all(code in backend_logs for code in [
    'AUTH_LOGIN_SUCCESS', 'AUTH_PASSWORD_CHANGED', 'RESIDENT_CREATED', 'ACCESS_DENIED', 'RESIDENT_DEACTIVATED'
]), 'Backend emits structured security audit event codes')
check(all(secret not in backend_logs for secret in [
    config['SeedAdmin__Password'], admin_new_password, resident_temp_password,
    resident_new_password, config['SeedAdmin__Email'], resident_email, token, resident_csrf
]), 'Backend logs redact passwords, emails, and tokens')

# Prior login requests consumed budget. Changing caller-supplied forwarding headers
# must not create new partitions at nginx's public edge.
for i in range(10 - login_attempts):
    check(request('/api/auth/login', {}, {'X-Forwarded-For': f'203.0.113.{i+10}'})[0] == 403, 'CSRF rejection consumes login budget')
status, headers, _ = request('/api/auth/login', {}, {'X-Forwarded-For': '198.51.100.9'})
check(status == 429 and int(headers['Retry-After']) > 0, 'Spoofed client IP cannot bypass the edge login limiter')
sql = '''SELECT current_user = 'locatarius_app'
AND NOT (SELECT rolsuper OR rolcreatedb OR rolcreaterole FROM pg_roles WHERE rolname = current_user)
AND NOT has_schema_privilege(current_user, 'public', 'CREATE')
AND NOT has_table_privilege(current_user, '"__EFMigrationsHistory"', 'UPDATE')
AND NOT has_table_privilege(current_user, '"__EFMigrationsHistory"', 'SELECT')
AND has_table_privilege(current_user, 'sessions', 'SELECT,INSERT,UPDATE,DELETE');'''
# Feed passwords through stdin to a process environment, never via command arguments.
script = '''read -r PGPASSWORD
export PGPASSWORD
exec psql -h postgres -U locatarius_app -d locatarius_db -At -v ON_ERROR_STOP=1
'''
result = command('exec', '-T', 'postgres', 'sh', '-c', script, data=config['RUNTIME_DB_PASSWORD'] + '\n' + sql)
check(result == 't', 'Runtime role has business DML but no DDL or migration-history access')
result = command('exec', '-T', 'postgres', 'psql', '-U', 'locatarius_admin', '-d', 'locatarius_db', '-Atc',
                 "SELECT NOT rolsuper AND NOT rolcreatedb AND NOT rolcreaterole FROM pg_roles WHERE rolname='locatarius_migrator'")
check(result == 't', 'Migration role is not a bootstrap superuser')
print('All HTTPS, CSP, security audit logging, E2E auth/RBAC/revocation, and database privilege smoke checks passed.')
