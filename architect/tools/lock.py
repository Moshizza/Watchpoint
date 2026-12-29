# lock.py [PR]: after a merge into main, does every packages.lock.json still list what the projects refer to?
import json,re,subprocess,sys
g=lambda *a:subprocess.check_output(['git','-C','repo',*a],text=True)
t='origin/main'
if len(sys.argv)>1: t=g('merge-tree','--write-tree','origin/main','pr/'+sys.argv[1]).split('\n')[0]
fs=[f for f in g('ls-tree','-r','--name-only',t).split('\n') if f.endswith(('.csproj','packages.lock.json','Directory.Build.props'))]
p=subprocess.Popen(['git','-C','repo','cat-file','--batch'],stdin=subprocess.PIPE,stdout=subprocess.PIPE)
T={}
for f in fs:
    p.stdin.write(f'{t}:{f}\n'.encode());p.stdin.flush();n=int(p.stdout.readline().split()[-1]);T[f]=p.stdout.read(n).decode('utf-8-sig');p.stdout.read(1)
refs={}
for f in fs:
    if f.endswith('.csproj'):
        r=set()
        for m in re.finditer(r'<ProjectReference\s+Include="([^"]+)"([^>]*)',T[f]):
            if 'ReferenceOutputAssembly="false"' in m[2]: continue
            r|={x.replace('\\','/').split('/')[-1][:-7].lower() for x in m[1].split(';')}
        refs[f.split('/')[-1][:-7].lower()]=r
bad=set()
for f in fs:
    if f.endswith('.lock.json'):
        for fw,d in json.loads(T[f])['dependencies'].items():
            L={k.lower():v for k,v in d.items()}
            for k,v in L.items():
                if v.get('type')=='Project' and k in refs:
                    have={x.lower() for x in v.get('dependencies',{}) if x.lower() in refs}
                    miss=refs[k]-have
                    if miss: bad.add(f'{f}: {k} lacks {sorted(miss)}')
for b in sorted(bad): print(b)
