#!/usr/bin/env python3
"""GitHub runner -> optional BE ProxyJump -> OCI. No secret is interpolated into a shell script."""
import argparse, ipaddress, json, os, re, shlex, shutil, subprocess, sys, tempfile
from pathlib import Path
from urllib.parse import urlparse

# JSON을 읽어 CHAT 안전 설정의 중복 키를 거절한다. 다른 키가 반복되면 기존과 같은 최종 값을 유지한다.
def parse_runtime_config(raw):
    # safety만 중복을 거절하고 다른 기존 JSON 필드의 last-wins 계약은 유지한다.
    objects=[]
    # 디코더가 사전을 만들기 전 키가 반복되는지 따로 기록한다.
    def pairs(items):
        value=dict(items); seen=set(); duplicates=set()
        for name,_ in items:
            if name in seen: duplicates.add(name)
            seen.add(name)
        objects.append((value,duplicates))
        return value
    value=json.loads(raw,object_pairs_hook=pairs)
    if isinstance(value,dict) and value.get('service')=='chat':
        for current,duplicates in objects:
            if ((current is value and 'safety' in duplicates)
                    or (current is value.get('safety') and duplicates)):
                raise RuntimeError('DUPLICATE_CHAT_SAFETY_JSON')
    return value

# 명령에 지정된 환경과 표준 입력을 전달한다. 실패하면 실행 파일명과 종료 코드만 예외에 포함한다.
def checked(argv, *, env=None, timeout=1800, input=None, show=False):
    p=subprocess.run(argv,env=env,input=input,text=True,capture_output=not show,timeout=timeout)
    if p.returncode: raise RuntimeError('transport command failed: '+argv[0]+' exit='+str(p.returncode))
    return '' if show else p.stdout

# 주소를 변환하지 않고 런타임 비교에 사용할 정규 HTTPS origin인지 검사한다.
def is_canonical_native_origin(value):
    # native 입력은 패턴이나 URL 전체가 아닌 정규 HTTPS origin 하나만 허용한다.
    if not isinstance(value,str) or not value or not value.isascii() or any(ord(c)<=32 or ord(c)>=127 for c in value):
        return False
    if '*' in value or '%' in value:
        return False
    try:
        u=urlparse(value); host=u.hostname; port=u.port
        if u.scheme!='https' or not host or u.username is not None or u.password is not None:
            return False
        if u.path or u.params or u.query or u.fragment or port in (0,443):
            return False

        # IP와 DNS의 대체 표기를 정규화해서 받지 않는다. runtime의 Ordinal 비교와 같은 값을 전달한다.
        try:
            address=ipaddress.ip_address(host)
            canonical_host='['+str(address)+']' if address.version==6 else str(address)
        except ValueError:
            labels=host.split('.')
            if len(host)>253 or len(labels)<2 or labels[-1].isdigit() or re.fullmatch(r'0x[0-9a-f]+',labels[-1]):
                return False
            if any(re.fullmatch(r'[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?',label) is None for label in labels):
                return False
            canonical_host=host
        return value=='https://'+canonical_host+(':'+str(port) if port is not None else '')
    except ValueError:
        return False

# CHAT에만 선택 origin 입력을 반영한다. 현재 값이나 브라우저 origin과 충돌하면 배포 전에 실패한다.
def apply_native_origin(c, optional_secret):
    # LL은 선택 CHAT 입력을 해석하지 않고 기존 config 객체를 그대로 사용한다.
    if c.get('service') != 'chat':
        return c

    # 명시한 기존 필드는 별도 Secret으로 복구하지 않는다. 충돌도 조용히 덮어쓰지 않는다.
    existing = c.get('native_origin')
    if 'native_origin' in c and not is_canonical_native_origin(existing):
        raise RuntimeError('INVALID_NATIVE_ORIGIN')
    if optional_secret != '' and not is_canonical_native_origin(optional_secret):
        raise RuntimeError('INVALID_CHAT_NATIVE_ORIGIN')
    if existing and optional_secret and existing != optional_secret:
        raise RuntimeError('NATIVE_ORIGIN_CONFLICT')

    # browser 원문은 보존한다. 기존 배포 계약이 허용하는 마지막 slash만 비교에서 제외한다.
    selected = optional_secret if optional_secret else existing
    browser = c.get('browser_origin')
    if selected is not None and isinstance(browser, str) and selected == browser.rstrip('/'):
        raise RuntimeError('NATIVE_ORIGIN_DUPLICATES_BROWSER')
    if optional_secret == '':
        return c

    updated = dict(c)
    updated['native_origin'] = optional_secret
    return updated

# CHAT 푸시 환경과 프로젝트 ID가 일치하는 경우만 공개 활성 값을 반영한 새 사전을 반환한다.
def apply_mobile_push(c, enabled, app_environment, project_id):
    # LL과 미설정 CHAT은 기존 JSON 객체를 그대로 전달한다. 공개 Actions 설정만 선택적으로 소비한다.
    if c.get('service') != 'chat' or (enabled == '' and app_environment == '' and project_id == ''):
        return c
    if enabled not in ('true','false'):
        raise RuntimeError('INVALID_CHAT_MOBILE_PUSH_ENABLED')
    if app_environment not in ('development','preview','production'):
        raise RuntimeError('INVALID_CHAT_MOBILE_PUSH_ENVIRONMENT')
    if not isinstance(project_id,str) or re.fullmatch(r'[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}',project_id) is None:
        raise RuntimeError('INVALID_CHAT_MOBILE_PUSH_PROJECT')

    # 원래 설정의 잘못된 값이나 다른 프로젝트/환경을 공개 override로 조용히 복구하지 않는다.
    # enabled는 명시적 운영 스위치이므로 기존 true를 false로 끄는 전환도 허용한다.
    if 'mobile_push' in c:
        existing=c['mobile_push']
        if (not isinstance(existing,dict)
                or not set(existing)<= {'enabled','app_environment','project_id'}
                or type(existing.get('enabled',False)) is not bool):
            raise RuntimeError('INVALID_EXISTING_CHAT_MOBILE_PUSH')
        configured='app_environment' in existing or 'project_id' in existing
        if existing.get('enabled',False) or configured:
            old_project=existing.get('project_id')
            if (existing.get('app_environment') not in ('development','preview','production')
                    or not isinstance(old_project,str)
                    or re.fullmatch(r'[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}',old_project) is None):
                raise RuntimeError('INVALID_EXISTING_CHAT_MOBILE_PUSH')
            if existing['app_environment'] != app_environment or old_project != project_id:
                raise RuntimeError('CHAT_MOBILE_PUSH_CONFIG_CONFLICT')

    updated=dict(c)
    updated['mobile_push']={'enabled':enabled=='true','app_environment':app_environment,'project_id':project_id}
    return updated

# CHAT 안전 옵션을 검증한 뒤 기존 구성과 명시적으로 전달받은 값을 합쳐 새 사전을 반환한다.
def apply_safety(c, enabled, account_deletion_enabled):
    # 공개 Actions 변수만 읽는다. 기존 유효 JSON은 빈 변수로 끄지 않고 최초 미구성만 false로 시작한다.
    if c.get('service') != 'chat':
        return c
    existing=c.get('safety',{})
    fields=('enabled','account_deletion_enabled')
    if (not isinstance(existing,dict) or not set(existing)<=set(fields)
            or any(type(existing.get(name,False)) is not bool for name in fields)):
        raise RuntimeError('INVALID_EXISTING_CHAT_SAFETY')

    # 기존의 유효한 플래그를 먼저 복사하고, 빈 문자열보다 명시적인 값에만 변경 권한을 준다.
    selected={name:existing.get(name,False) for name in fields}
    for name, value in zip(fields,(enabled,account_deletion_enabled)):
        if value not in ('','true','false'):
            raise RuntimeError('INVALID_CHAT_SAFETY_'+name.upper())
        if value != '':
            selected[name]=value=='true'
    updated=dict(c)
    updated['safety']=selected
    return updated

# 릴리스 정보를 검증하고 임시 설정과 키로 지정 OCI 인스턴스에 파일을 전달해 배포 작업을 요청한다.
def main():
    ap=argparse.ArgumentParser();ap.add_argument('--service',choices=['ll','chat'],required=True)
    ap.add_argument('--image',required=True);a=ap.parse_args()
    sha=os.environ['GITHUB_SHA'];runid=os.environ['GITHUB_RUN_ID'];attempt=os.environ['GITHUB_RUN_ATTEMPT']
    if not re.fullmatch('[0-9a-f]{40}',sha) or not runid.isdigit() or not attempt.isdigit(): raise RuntimeError('invalid release identity')
    if not re.fullmatch(r'ghcr\.io/[a-z0-9_.-]+/[a-z0-9_.-]+@sha256:[0-9a-f]{64}',a.image): raise RuntimeError('immutable image required')

    # 릴리스 식별자를 검증한 뒤 수신 호스트를 확인하고 같은 식별자로 쓸 임시 경로를 정한다.
    host=str(ipaddress.IPv4Address(os.environ['OCI_HOST'])); user=os.environ.get('OCI_USERNAME','ubuntu')
    if user!='ubuntu': raise RuntimeError('this package requires reviewed ubuntu sudo access')
    release=f'{sha}-{runid}-{attempt}';remote=f'/home/ubuntu/.local/translacat-incoming/{release}'
    env=dict(os.environ);agent_pid=None
    with tempfile.TemporaryDirectory(prefix='tc-release-') as tmp:
        tmp=Path(tmp);os.chmod(tmp,0o700)
        # 수신 작업에 필요한 각 입력을 분리해 임시 디렉터리에 경로와 제한된 접근 권한을 부여한다.
        def secret(name,value):
            p=tmp/name;p.write_text(value,encoding='utf-8');p.chmod(0o600);return p
        config=parse_runtime_config(os.environ['RUNTIME_CONFIG_JSON'])
        if config.get('service')!=a.service: raise RuntimeError('runtime service mismatch')
        if urlparse(config.get('public_url','')).hostname!=host: raise RuntimeError('runtime public URL must match OCI_HOST')
        # CHAT origin 검사는 runtime 파일·키·SSH 처리를 시작하기 전에 끝낸다.
        if a.service=='chat':
            config=apply_native_origin(config,os.environ.get('CHAT_NATIVE_ORIGIN',''))
            config=apply_mobile_push(config,os.environ.get('CHAT_MOBILE_PUSH_ENABLED',''),
                os.environ.get('CHAT_MOBILE_PUSH_APP_ENVIRONMENT',''),os.environ.get('CHAT_MOBILE_PUSH_PROJECT_ID',''))
            config=apply_safety(config,os.environ.get('CHAT_SAFETY_ENABLED',''),
                os.environ.get('CHAT_ACCOUNT_DELETION_ENABLED',''))
        # Registry identity is derived from this workflow, not from an uploaded password.
        config['registry_user']=os.environ['GITHUB_ACTOR']
        runtime=secret('runtime.json',json.dumps(config,ensure_ascii=False))
        token=secret('registry-token',os.environ['GHCR_TOKEN'])
        secret('known_hosts',os.environ['SSH_KNOWN_HOSTS'].strip()+'\n')
        if 'PRIVATE KEY' in os.environ['SSH_KNOWN_HOSTS']: raise RuntimeError('known_hosts must contain server public host keys only')
        key=secret('target-key',os.environ['SSH_PRIVATE_KEY'].rstrip()+'\n')
        ask=tmp/'askpass.sh';ask.write_text('#!/bin/sh\nprintf "%s\\n" "$TC_KEY_PASSPHRASE"\n');ask.chmod(0o700)

        # 파일과 자격을 확인한 뒤 이 릴리스에서만 사용하는 에이전트를 시작한다.
        out=checked(['ssh-agent','-s'])
        env['SSH_AUTH_SOCK']=re.search(r'SSH_AUTH_SOCK=([^;]+);',out).group(1)
        agent_pid=int(re.search(r'SSH_AGENT_PID=(\d+);',out).group(1))
        env.update(SSH_ASKPASS=str(ask),SSH_ASKPASS_REQUIRE='force',DISPLAY='unused:0',TC_KEY_PASSPHRASE=os.environ.get('SSH_PASSPHRASE',''))
        try:
            checked(['ssh-add',str(key)],env=env,timeout=30,input='')
            # Separate target and jump keys. Agent forwarding is never enabled.
            common=f'''  User ubuntu
  Port 22
  BatchMode yes
  IdentitiesOnly yes
  StrictHostKeyChecking yes
  UserKnownHostsFile {tmp}/known_hosts
  GlobalKnownHostsFile /dev/null
  UpdateHostKeys no
  ForwardAgent no
  ConnectTimeout 15
  ServerAliveInterval 20
  ServerAliveCountMax 3
'''
            text=f'Host target\n  HostName {host}\n  IdentityFile {key}\n'+common
            jump=os.environ.get('BE_JUMP_HOST','').strip()
            if jump:
                jump=str(ipaddress.IPv4Address(jump));jk=secret('jump-key',os.environ['BE_JUMP_PRIVATE_KEY'].rstrip()+'\n')
                env['TC_KEY_PASSPHRASE']=os.environ.get('BE_JUMP_PASSPHRASE','')
                checked(['ssh-add',str(jk)],env=env,timeout=30,input='')
                text+='  ProxyJump jump\nHost jump\n  HostName '+jump+'\n  IdentityFile '+str(jk)+'\n'+common
            secret('ssh_config',text)
            ssh=['ssh','-F',str(tmp/'ssh_config')]
            # 대상 경로 권한을 제한한 뒤 설정과 실행 스크립트를 전송한다. 전송이 끝난 뒤에 원격 배포를 호출한다.
            checked(ssh+['target','umask 077; mkdir -p '+remote],env=env,timeout=45)
            checked(['scp','-q','-F',str(tmp/'ssh_config'),str(runtime),str(token),'deploy/oci/deploy.py','target:'+remote+'/'],env=env,timeout=60)
            command=['sudo','-n','python3',remote+'/deploy.py','--service',a.service,'--config',remote+'/runtime.json',
                '--image',a.image,'--sha',sha,'--release-id',release,'--registry-token',remote+'/registry-token']
            # deploy.py only emits allowlisted diagnostics; no remote docker/SQL output is streamed.
            checked(ssh+['target',shlex.join(command)],env=env,timeout=2400,show=True)
        # 성공 여부와 관계없이 업로드한 임시 자격과 에이전트를 정리한다.
        finally:
            try: checked(['ssh','-F',str(tmp/'ssh_config'),'target','rm -f '+remote+'/runtime.json '+remote+'/registry-token'],env=env,timeout=30)
            except Exception: pass
            if agent_pid:
                try: os.kill(agent_pid,15)
                except ProcessLookupError: pass
    return 0
if __name__=='__main__':
    try: sys.exit(main())
    except Exception as e:
        # An exception object can contain SSH arguments; report its class, not secret-bearing input.
        print('RELEASE_TRANSPORT_FAILED: '+type(e).__name__+'; check SSH path/key/known_hosts and deployment status.',file=sys.stderr)
        sys.exit(1)
