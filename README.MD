Xiangyao
---

[![Build Status](https://dev.azure.com/fallenwood/Public%20Projects/_apis/build/status%2FXiangyao%2F%5BCI%5D%20Xiangyao?branchName=master)](https://dev.azure.com/fallenwood/Public%20Projects/_build/latest?definitionId=28&branchName=master) [![Docker Image Size](https://badgen.net/docker/size/fallenwood/xiangyao?icon=docker&label=image%20size)](https://hub.docker.com/r/fallenwood/xiangyao/)

## Introduction
Xiangyao (相繇) is a reverse proxy integrated with YARP, Docker.Net and Xiangyao.Acme.

## Usage

### Docker provider

From the repository root, build and start the [HTTP example](examples/docker-docker):

```sh
docker compose -f examples/docker-docker/docker-compose.yaml up --build -d
curl --fail --retry 10 --retry-all-errors --retry-delay 1 http://127.0.0.1:5000/
docker compose -f examples/docker-docker/docker-compose.yaml down --volumes
```

The [Unix socket example](examples/docker-docker-unixdomain) uses the same commands with `examples/docker-docker-unixdomain/docker-compose.yaml`. Run one example at a time: both use port 5000. They require access to the Docker daemon socket (set `DOCKER_SOCKET` if not `/var/run/docker.sock`). Only run these examples in a trusted Docker environment.

### Standalone file provider

With the .NET 11 SDK and PowerShell 7.3 or later, run the [file-provider example](examples/standalone-file) from the repository root:

```sh
pwsh -File examples/standalone-file/run.ps1
```

In another terminal, run `curl --fail http://localhost:5000/` to proxy to `https://example.com/`. Edit [xiangyao.json](examples/standalone-file/xiangyao.json) to change the upstream. Stop the proxy with Ctrl+C.

### Behind Cloudflare or another TLS-terminating proxy

Xiangyao ignores `X-Forwarded-Proto` unless you configure the IP addresses or CIDR ranges of the proxies that connect directly to it. For example, in `appsettings.json` (or `xiangyao.json` when using the File provider):

```json
{
  "Forwarding": {
    "KnownProxies": ["192.0.2.10"],
    "KnownNetworks": ["2001:db8:1234::/48"]
  }
}
```

Replace these example addresses with actual trusted peers. For Cloudflare, use its [published IPv4 and IPv6 ranges](https://www.cloudflare.com/ips/) if it connects directly, and restrict direct access to the origin at the firewall. In containers, `Forwarding__KnownProxies__0` and `Forwarding__KnownNetworks__0` (incrementing the index) are equivalent environment variables. Only the nearest hop's scheme is accepted; forwarded host and client IP headers are not trusted by this setting.

### ACME certificates

Enable HTTPS certificate issuance with Let's Encrypt:

```bash
xiangyao --https --lets-encrypt --acme-email admin@example.com --acme-domain-names example.com
```

Use ZeroSSL instead with an account email. Xiangyao obtains the required EAB credentials from ZeroSSL automatically, matching acme.sh behavior:

```bash
xiangyao --https --zero-ssl --acme-email admin@example.com --acme-domain-names example.com
```

You can also pass dashboard-generated EAB credentials explicitly with `--zero-ssl-eab-kid` and `--zero-ssl-eab-hmac-key`.

An explicit `--acme-domain-names` list overrides Docker discovery. Without one, the Docker provider requests certificates for DNS hostnames from enabled routes. ACME uses HTTP-01, so make port 80 reachable for validation. ACME HTTPS serves the full certificate chain on HTTP/1.1 and HTTP/2; do not configure HTTP/3 on an ACME endpoint because Kestrel does not support its dynamic certificate-chain callback over QUIC.

## Integration tests

Run the application-level suite on .NET 10 and .NET 11 from the repository root:

```sh
dotnet test tests/Xiangyao.UnitTests/Xiangyao.UnitTests.csproj -c Release \
  --filter 'FullyQualifiedName~Xiangyao.UnitTests.Integration'
```

The tests use real Xiangyao/YARP hosts with ephemeral ports and temporary files. Mock upstreams, Docker API, ACME authorities, and an OTLP collector verify file/Docker route reload, TCP and Unix socket forwarding, compression, TLS and HTTP-01, Portal, and telemetry. They do not need a Docker daemon, internet access, or real ACME credentials. Unix socket forwarding is exercised on supported Unix hosts. The executable uses HTTP-01; the suite does not cover DNS-01 or TLS-ALPN-01 library integrations, or HTTP/3 transport. Azure Pipelines runs the suite before building the Docker images.

## Performance
See [benchmarks](./benchmarks/README.MD "")
