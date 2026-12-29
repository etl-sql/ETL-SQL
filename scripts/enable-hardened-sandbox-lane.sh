#!/usr/bin/env bash
# Prepares a Linux host (or CI runner) to run the Hardened sandbox lifecycle lane:
# DockerHardenedSandboxLifecycleTests. Without this, that lane skips with a precise diagnostic
# rather than silently degrading to an ordinary runtime.
#
# It installs gVisor, registers it with the Docker daemon, and gives the locally built worker image
# a real registry digest through a loopback registry, because Hardened mode refuses a mutable tag or
# a local image ID by design.
#
# gVisor is pinned: the release below is checked against the checksums stored here, and any other runsc
# already on the host is refused. To move the pin, change the release and both checksums together.
#
# Usage:  sudo bash scripts/enable-hardened-sandbox-lane.sh [worker-image-tag] [runtime-record.json]
# Then:   export ETLSQL_SANDBOX_WORKER_DIGEST_IMAGE=$(cat "$PINNED_FILE")
set -euo pipefail

WORKER_TAG="${1:-etlsql-sandbox-worker-test:local}"
REGISTRY_PORT="${ETLSQL_SANDBOX_REGISTRY_PORT:-5000}"
REGISTRY_HOST="127.0.0.1:${REGISTRY_PORT}"
REPO="localhost:${REGISTRY_PORT}/etlsql-sandbox-worker"
PINNED_FILE="${ETLSQL_SANDBOX_PINNED_FILE:-/tmp/etlsql-pinned-worker-image}"
RUNTIME_RECORD="${2:-/tmp/etlsql-hardened-runtime.json}"

GVISOR_RELEASE="20260810"
RUNSC_SHA512="4463ce276e207f5a516a08ec627a768a19cf7bed0094d522b0810bee3424585caa8d344e093204012b974f5c508ab2362dcb0d7236f0c1992fccc426beeb7ffc"
SHIM_SHA512="2e1351fecd1c791000d8d309052d589ad4db23f9cde13de1036ea13299108fa421ded5fa1493d556d35bd22e97db3ace10a7f032c703c5c11dd99f0b5dcb63f9"

if [ "$(id -u)" -ne 0 ]; then
    echo "This script installs packages and restarts Docker; run it with sudo." >&2
    exit 1
fi

if ! command -v docker >/dev/null 2>&1; then
    echo "Docker is required but not installed." >&2
    exit 1
fi

# The checksums above are for x86_64, the only architecture this lane runs on.
if [ "$(uname -m)" != "x86_64" ]; then
    echo "This lane is pinned to the x86_64 gVisor build; this host is $(uname -m)." >&2
    exit 1
fi

verify_sha512() {
    echo "$2  $1" | sha512sum --check --status \
        || { echo "$1 is not the pinned gVisor ${GVISOR_RELEASE} build." >&2; exit 1; }
}

if ! command -v runsc >/dev/null 2>&1; then
    echo "==> installing gVisor ${GVISOR_RELEASE}"
    DOWNLOAD_DIR=$(mktemp -d)
    trap 'rm -rf "$DOWNLOAD_DIR"' EXIT
    for name in runsc containerd-shim-runsc-v1; do
        curl -fsSL --retry 3 --retry-delay 5 -o "${DOWNLOAD_DIR}/${name}" \
            "https://storage.googleapis.com/gvisor/releases/release/${GVISOR_RELEASE}/x86_64/${name}"
    done
    verify_sha512 "${DOWNLOAD_DIR}/runsc" "$RUNSC_SHA512"
    verify_sha512 "${DOWNLOAD_DIR}/containerd-shim-runsc-v1" "$SHIM_SHA512"
    install -m 0755 "${DOWNLOAD_DIR}/runsc" "${DOWNLOAD_DIR}/containerd-shim-runsc-v1" /usr/local/bin/
    hash -r
fi

# Check what will run, whether it was just installed or already here.
RUNSC_PATH=$(readlink -f "$(command -v runsc)")
SHIM_PATH=$(command -v containerd-shim-runsc-v1) \
    || { echo "containerd-shim-runsc-v1 is not installed." >&2; exit 1; }
SHIM_PATH=$(readlink -f "$SHIM_PATH")
verify_sha512 "$RUNSC_PATH" "$RUNSC_SHA512"
verify_sha512 "$SHIM_PATH" "$SHIM_SHA512"

echo "==> registering runsc with the Docker daemon"
runsc install
systemctl restart docker
sleep 5
docker info --format '{{json .Runtimes}}' | grep -q '"runsc"' \
    || { echo "runsc did not register with the daemon." >&2; exit 1; }

echo "==> verifying the hardened runtime actually runs a container"
docker run --rm --runtime runsc alpine:latest true

echo "==> recording the runtime identity"
mkdir -p "$(dirname "$RUNTIME_RECORD")"
SOURCE_COMMIT=$(git -c safe.directory='*' -C "$(dirname "$0")" rev-parse HEAD 2>/dev/null || echo unknown) \
GVISOR_RELEASE="$GVISOR_RELEASE" RUNSC_PATH="$RUNSC_PATH" SHIM_PATH="$SHIM_PATH" \
    python3 - "$RUNTIME_RECORD" <<'PY'
import hashlib, json, os, platform, re, subprocess, sys

def run(*command):
    return subprocess.run(command, check=True, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True).stdout.strip()

def sha256(path):
    with open(path, "rb") as source:
        return hashlib.sha256(source.read()).hexdigest()

docker = json.loads(run("docker", "info", "--format", "{{json .}}"))
runsc = docker["Runtimes"]["runsc"]
registered = os.path.realpath(runsc["path"])
if registered != os.environ["RUNSC_PATH"]:
    sys.exit(f"Docker runs {registered}, not the verified {os.environ['RUNSC_PATH']}.")

# runsc uses its built-in default platform unless the registration passes one.
arguments = runsc.get("runtimeArgs") or []
chosen = re.search(r"--?platform[= ](\S+)", " ".join(arguments))
default = re.search(r'which platform to use:.*\(default "?(\w+)"?\)', run("runsc", "flags"))
if not chosen and not default:
    sys.exit("The runsc platform could not be determined.")

record = {
    "sourceCommit": os.environ["SOURCE_COMMIT"],
    "gvisorRelease": os.environ["GVISOR_RELEASE"],
    "runsc": {
        "path": registered,
        "sha256": sha256(registered),
        "version": run("runsc", "--version").splitlines()[0],
        "platform": (chosen or default).group(1),
        "platformSource": "runtimeArgs" if chosen else "runsc default",
    },
    "shim": {"path": os.environ["SHIM_PATH"], "sha256": sha256(os.environ["SHIM_PATH"])},
    "host": {"cgroupVersion": docker["CgroupVersion"], "cgroupDriver": docker["CgroupDriver"],
             "kernel": platform.release(), "operatingSystem": docker["OperatingSystem"]},
    "docker": {"serverVersion": docker["ServerVersion"], "defaultRuntime": docker["DefaultRuntime"],
               "runtimes": {name: {key: runtime[key] for key in ("path", "runtimeType", "runtimeArgs") if runtime.get(key)}
                            for name, runtime in docker["Runtimes"].items()}},
}
with open(sys.argv[1], "w", encoding="utf-8") as target:
    json.dump(record, target, indent=2)
    target.write("\n")
PY
cat "$RUNTIME_RECORD"

echo "==> pinning ${WORKER_TAG} to a registry digest"
docker image inspect "$WORKER_TAG" >/dev/null 2>&1 \
    || { echo "Build the worker image first (scripts/Test-SandboxWorkerImage.ps1)." >&2; exit 1; }
docker rm -f etlsql-sandbox-registry >/dev/null 2>&1 || true
docker run -d --name etlsql-sandbox-registry -p "${REGISTRY_HOST}:5000" registry:2 >/dev/null
for _ in $(seq 1 30); do
    curl -fsS "http://${REGISTRY_HOST}/v2/" >/dev/null 2>&1 && break
    sleep 1
done

docker tag "$WORKER_TAG" "${REPO}:v1"
docker push "${REPO}:v1" >/dev/null
PINNED=$(docker image inspect --format '{{range .RepoDigests}}{{println .}}{{end}}' "${REPO}:v1" \
    | grep "^localhost:${REGISTRY_PORT}/" | head -1)
[ -n "$PINNED" ] || { echo "The image did not receive a registry digest." >&2; exit 1; }
printf '%s' "$PINNED" > "$PINNED_FILE"

cat <<EOF

Hardened sandbox lane is ready.

  runsc:        $(runsc --version | head -1)
  pinned image: ${PINNED}
  runtime record: ${RUNTIME_RECORD}

Run the lane with:

  export ETLSQL_SANDBOX_WORKER_DIGEST_IMAGE=\$(cat ${PINNED_FILE})
  dotnet test tests/ETL-SQL.Tests/ETL-SQL.Tests.csproj \\
      --filter "FullyQualifiedName~DockerHardenedSandboxLifecycleTests" -m:1

Evidence from this lane is Hardened. Evidence from DockerStandardSandboxLifecycleTests is not.
EOF
