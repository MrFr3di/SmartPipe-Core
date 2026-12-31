"""Verify a downloaded Publish NuGet run. Run from the repository root."""
import argparse
from datetime import datetime
import hashlib
import json
from pathlib import Path
import subprocess
from zipfile import ZipFile

from consumer_reports import verify_reports

SHA256_PREFIX = 'sha256:'


def require(condition, label):
    if not condition:
        raise ValueError(label)


def digest(data):
    return hashlib.sha256(data).hexdigest()


def read(path):
    return json.loads(path.read_bytes())


def verify(version, run_id, directory, archive, received):
    tag = 'v' + version
    datetime.strptime(received, '%Y-%m-%dT%H:%M:%SZ')
    sha = subprocess.check_output(['git', 'rev-parse', '--verify', f'refs/tags/{tag}^{{commit}}'],
                                  text=True).strip()
    run = read(directory / f'{run_id}.json')
    release = read(directory / f'{tag}.json')
    require(run['id'] == run_id and run['head_sha'] == sha and run['conclusion'] == 'success'
            and run['head_branch'] == 'main' and run['event'] == 'workflow_dispatch'
            and run['run_attempt'] == 1
            and run['path'] == '.github/workflows/publish-nuget.yml'
            and run['repository']['full_name'] == 'MrFr3di/SmartPipe-Core', 'workflow')
    require(release['tag_name'] == tag and release['immutable'] and not release['draft'], tag)
    jobs = read(directory / 'jobs.json')['jobs']
    require(all(j['run_id'] == run_id and j['head_sha'] == sha for j in jobs), 'job provenance')
    require({'publish', 'github-release'} <= {j['name'] for j in jobs if j['conclusion'] == 'success'},
            'a completed publishing run is required')
    producer, records = verify_artifacts(version, run_id, directory, archive, jobs, sha)
    assets, expected = verify_assets(version, sha, release, directory, producer)
    published = {}
    for name in sorted(expected):
        if name.endswith('.nupkg'):
            package = directory / 'nuget' / name
            subprocess.run(['pwsh', '-NoProfile', '-File', 'eng/compare-nuget-package-payload.ps1',
                            str(directory / 'release' / name), str(package)], check=True, stdout=subprocess.DEVNULL)
            published[name] = digest(package.read_bytes())
    return dict(tag=tag, sha=sha, release=release['id'], workflow=run['workflow_id'], run=run_id,
                attempt=run['run_attempt'], retrievedUTC=received, artifacts=records,
                jobs={j['name']: j['id'] for j in jobs}, releaseAssets=assets, nugetSHA256=published)


def verify_artifacts(version, run_id, directory, archive, jobs, sha):
    sources = {f'nuget-packages-{version}': 'validation / build-test-pack',
               'windows-release-validation-reports': 'windows-validation / build-test-pack',
               'postgresql-consumer-results': 'postgresql-validation / PostgreSQL package consumers'}
    artifacts = read(directory / 'artifacts.json')['artifacts']
    require(len(artifacts) == len(sources) and {a['name'] for a in artifacts} == sources.keys(), 'artifact set')
    manifest = json.loads(subprocess.check_output(['git', 'show', f'{sha}:eng/consumer-scenarios.json']))
    roots = {f'nuget-packages-{version}': 'artifacts/consumers/',
             'windows-release-validation-reports': 'consumers/',
             'postgresql-consumer-results': ''}
    records = []
    for a in sorted(artifacts, key=lambda a: a['name']):
        job, = [j for j in jobs if j['name'].startswith(sources[a['name']])
                and j['conclusion'] == 'success']
        path = archive / f"{a['id']}.zip"
        require(a['workflow_run']['id'] == run_id and a['workflow_run']['head_sha'] == sha
                and a['digest'] == SHA256_PREFIX + digest(path.read_bytes()), path)
        with ZipFile(path) as z:
            require(len(z.namelist()) == len(set(z.namelist())) and z.testzip() is None, path)
            root = roots[a['name']]
            names = [name for name in z.namelist() if name.endswith('/result.json')]
            require(all(name.startswith(root) for name in names), path)
            reports = ((name[len(root):], z.read(name)) for name in names)
            count = verify_reports(manifest, reports, version, 'release' if root else 'postgresql')
        records.append(dict(name=a['name'], id=a['id'], digest=a['digest'], job=job['id'],
                            created=a['created_at'], passedReports=count))
        if a['name'] == f'nuget-packages-{version}':
            producer = path
    return producer, records


def verify_assets(version, sha, release, directory, producer):
    graph = json.loads(subprocess.check_output(['git', 'show', f'{sha}:eng/package-graph.json']))['packages']
    ids = {p['id'] for p in graph if p['baselineVersion'] == 'previous-stable'}
    require(len(ids) == len(graph), 'comparator coverage')
    assets = {a['name']: a['digest'] for a in release['assets']}
    expected = {f'{i}.{version}.{ext}' for i in ids for ext in ('nupkg', 'snupkg')}
    require(len(assets) == len(release['assets']) and assets.keys() == expected | {'SHA256SUMS', 'RELEASE_NOTES.md'}, 'assets')
    with ZipFile(producer) as z:
        prefix = 'artifacts/packages/'
        archives = {n for n in z.namelist() if n.startswith(prefix) and n.endswith(('.nupkg', '.snupkg'))}
        require(archives == {prefix + name for name in expected}, 'producer package set')
        for name, checksum in assets.items():
            data = (directory / 'release' / name).read_bytes()
            require(data == z.read(prefix + name) and SHA256_PREFIX + digest(data) == checksum, name)
        manifest = json.loads(z.read(prefix + 'manifest.json'))
        require(manifest['mode'] == 'release' and manifest['version'] == version, 'manifest')
        hashes = {}
        for p in manifest['packages']:
            require(p['id'] in ids and p['version'] == version, p['id'])
            for ext in ('nupkg', 'snupkg'):
                name = f"{p['id']}.{version}.{ext}"
                require(p[ext + 'Path'] == prefix + name and name not in hashes, name)
                hashes[name] = p[ext + 'Sha256']
                require(assets[name] == SHA256_PREFIX + hashes[name], name)
        lines = z.read(prefix + 'SHA256SUMS').decode().splitlines()
        require(len(lines) == len(expected) and hashes.keys() == expected and
                set(lines) == {f'{value}  {name}' for name, value in hashes.items()}, 'SHA256SUMS')
    return assets, expected


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('version')
    parser.add_argument('run_id', type=int)
    parser.add_argument('directory', type=Path)
    parser.add_argument('archive', type=Path)
    parser.add_argument('received')
    print(json.dumps(verify(**vars(parser.parse_args())), indent=2, sort_keys=True))
