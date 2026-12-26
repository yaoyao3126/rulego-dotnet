"""Maps every Go test function of RuleGo to the .NET test that covers it.

Sources:
  * The Go tests of the upstream commit the port follows (UPSTREAM), read from git, not from the working tree.
  * Golden/*.json recordings: a Go test is "replayed" when cases it produced are replayed by the .NET suite.
  * coverage.json: hand-written mapping, Go file -> {Go test or "*": ".NET test" or "n/a: reason"}.
Writes docs/GO-TESTS.md and prints the Go tests that have no entry.

Run from the repository root: python dotnet/tests/coverage/trace.py
"""
import collections, io, json, os, re, subprocess, sys, tarfile

ROOT = os.path.abspath(os.path.join(os.path.dirname(__file__), '..', '..', '..'))
DOTNET = os.path.join(ROOT, 'dotnet')
GOLDEN = os.path.join(DOTNET, 'tests', 'RuleGo.Tests', 'Golden')
UPSTREAM = 'b9327a622903d779db4a107d675629ee5bbed9f6'  # github.com/rulego/rulego, main
SKIP_DIRS = ('server', 'examples', 'dotnet', '.git', 'node_modules')

PKG_DIRS = {  # Go package name as recorded -> directory
    'action': 'components/action', 'common': 'components/common', 'filter': 'components/filter',
    'flow': 'components/flow', 'flow_test': 'components/flow', 'transform': 'components/transform',
    'external': 'components/external', 'engine': 'engine', 'rulego': '.', 'integration': 'test/integration',
}


def go_tests():
    git = subprocess.run(['git', '-C', ROOT, 'archive', UPSTREAM], capture_output=True)
    if git.returncode:
        sys.exit(f'{git.stderr.decode().strip()}\nFetch it first: git fetch https://github.com/rulego/rulego.git {UPSTREAM}')
    out = []
    with tarfile.open(fileobj=io.BytesIO(git.stdout)) as tar:
        for m in sorted(tar.getmembers(), key=lambda m: (m.name.count('/') > 0, os.path.dirname(m.name), m.name)):
            if m.name.endswith('_test.go') and m.name.split('/')[0] not in SKIP_DIRS:
                text = tar.extractfile(m).read().decode('utf-8')
                out += [(m.name, name) for name in re.findall(r'^func (Test\w+)\(', text, re.M)]
    return out


def replayed():
    """(directory, Go test) pairs whose recorded cases the .NET replay tests run."""
    hits = collections.Counter()

    def add(test, n=1):
        if not test:
            return
        pkg, _, rest = test.partition('.')
        name = rest.split('.')[0]
        if pkg in PKG_DIRS and name.startswith('Test'):
            hits[(PKG_DIRS[pkg], name)] += n

    comp = json.load(open(os.path.join(GOLDEN, 'components.json'), encoding='utf-8'))
    for i in comp['inits']:
        key = str((i.get('conf') or {}).get('certKeyFile', ''))
        if not (key.startswith('/tmp/Test') and i['err'] is None):
            add(i.get('test'))
    for r in comp['runs']:
        node = next(iter(r['nodes'].values()))
        conf = node.get('conf') or {}
        if node.get('type') == 'exec' and conf.get('cmd') in ('ls', 'sleep', 'dir', 'pwd'):
            continue
        if node.get('type') == 'for' and conf.get('range') == '' and 'rangeObject' in json.dumps(r['msgs']):
            continue
        add(r.get('test'))
    eng = json.load(open(os.path.join(GOLDEN, 'engine.json'), encoding='utf-8'))
    for n in eng['news']:
        add(n.get('test'))
    for r in eng['runs']:
        if 'can not found the function' not in json.dumps(r['ends']):
            add(r.get('test'))
    return hits


def dotnet_tests():
    """{test class: {test method}} from the .NET test sources ([Fact]/[Theory] methods)."""
    out = collections.defaultdict(set)
    tests_dir = os.path.join(DOTNET, 'tests')
    for d, dirs, files in os.walk(tests_dir):
        dirs[:] = [x for x in dirs if x not in ('bin', 'obj')]
        for f in files:
            if not f.endswith('.cs'):
                continue
            lines = open(os.path.join(d, f), encoding='utf-8').read().splitlines()
            decl = re.compile(r'(\s*)(?:public |internal |private |file )?(?:sealed |static |abstract |partial )*class (\w+)')
            indents = [len(m.group(1)) for m in map(decl.match, lines) if m]
            top = min(indents, default=0)  # nested helper classes are indented deeper than test classes
            cls = None
            pending = False
            for line in lines:
                m = decl.match(line)
                if m and len(m.group(1)) == top:
                    cls = m.group(2)
                if re.search(r'\[(Fact|Theory)\b', line):
                    pending = True
                m = re.search(r'\b(?:void|Task|ValueTask)\s+(\w+)\s*\(', line)
                if m and pending and cls:
                    out[cls].add(m.group(1))
                    pending = False
    return out


def check_refs(mapping, known):
    """Hand mappings must name test methods that exist."""
    bad = []
    for path, entries in mapping.items():
        for name, text in entries.items():
            if text.startswith('n/a'):
                continue
            refs = re.findall(r'\b([A-Z]\w*Tests?)\.(\w+)', text)
            for cls, group in re.findall(r'\b([A-Z]\w*Tests?) \(([^)]*)\)', text):  # "Class (A, B, C)"
                refs += [(cls, m.strip()) for m in group.split(',')]
            for cls, method in refs:
                if method not in known.get(cls, ()):
                    bad.append(f'{path} {name}: {cls}.{method}')
    return bad


def main():
    tests = go_tests()
    hits = replayed()
    mapping = json.load(open(os.path.join(os.path.dirname(__file__), 'coverage.json'), encoding='utf-8'))
    rows, missing = [], []
    stats = collections.Counter()
    for path, name in tests:
        d = os.path.dirname(path) or '.'
        file_map = mapping.get(path, {})
        hand = file_map.get(name) or file_map.get('*')
        rep = hits.get((d, name), 0)
        parts = []
        if rep:
            parts.append(f'replay ({rep} cases)')
        if hand:
            parts.append(hand)
        if not parts:
            missing.append(f'{path} {name}')
            parts.append('**not covered**')
            stats['not covered'] += 1
        elif hand and hand.startswith('n/a') and not rep:
            stats['not applicable'] += 1
        else:
            stats['covered'] += 1
        rows.append(f'| `{path}` | {name} | {"; ".join(parts)} |')
    with open(os.path.join(DOTNET, 'docs', 'GO-TESTS.md'), 'w', encoding='utf-8', newline='\n') as fh:
        fh.write('# Go test → .NET coverage\n\n')
        fh.write('Generated by `dotnet/tests/coverage/trace.py`. "replay" means the inputs and outputs that this Go test produced '
                 'were recorded and are re-run against .NET by `Golden/ComponentReplayTests` or `Golden/EngineReplayTests`; '
                 'other entries name the hand-ported .NET test. "n/a" entries say why a Go test has no .NET counterpart.\n\n')
        fh.write(f'Go tests of upstream commit `{UPSTREAM[:7]}`. Test functions: {len(tests)}. Covered: {stats["covered"]}. '
                 f'Not applicable: {stats["not applicable"]}. Not covered: {stats["not covered"]}.\n\n')
        fh.write('| Go file | Test | .NET coverage |\n|---|---|---|\n')
        fh.write('\n'.join(rows) + '\n')
    print(f'{len(tests)} tests; covered {stats["covered"]}, n/a {stats["not applicable"]}, missing {len(missing)}')
    print('\n'.join(missing))
    bad = check_refs(mapping, dotnet_tests())
    if bad:
        print('mapped .NET tests that do not exist:')
        print('\n'.join(bad))
    if missing or bad:
        sys.exit(1)


if __name__ == '__main__':
    main()
