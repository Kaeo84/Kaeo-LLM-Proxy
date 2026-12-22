# Linux build agent

The `Build (Linux)` configuration needs a Linux agent with the .NET SDK. The `Container Image`
configuration additionally needs a working container engine.

## Why the podman client in the agent, with the service on the host

Building images inside the agent container would mean either a nested VM or docker-in-docker.
Both are slower and both throw away the layer cache when the agent container is recreated, which
makes every image build a cold build.

Instead the agent container carries only the podman **client**, and `CONTAINER_HOST` points it at
the host's podman socket. Builds run on the host engine, the layer cache persists, and the agent
container stays unprivileged.

## Starting the host's podman socket

On the host, as the account that owns the builds:

```bash
systemctl --user enable --now podman.socket
```

Note the socket path rootless mode uses, and make sure the agent can reach it:

```bash
systemctl --user status podman.socket
ls -l /run/user/$(id -u)/podman/podman.sock
```

## Running the agent

```bash
docker build -t kaeo-teamcity-agent ci/agent
```

Then start it with the socket mounted and the capability advertised, so TeamCity only schedules
image builds here. Mount the socket read-write (podman speaks a bidirectional stream, not a
request/response protocol) and set `CONTAINER_HOST` to match the mount point:

```bash
docker run -d --name teamcity-agent-kaeo \
  -v /run/user/1000/podman/podman.sock:/var/run/podman/podman.sock \
  -e CONTAINER_HOST=unix:///var/run/podman/podman.sock \
  -e VCS_USER=... -e VCS_PASSWORD=... \
  -v /opt/teamcity-agent/conf:/data/conf \
  kaeo-teamcity-agent
```

## Telling TeamCity what this agent can do

In the agent's *Capabilities* tab add:

| Type | Parameter | Value |
|---|---|---|
| property | `container` | `podman` |

The `Container Image` build configuration requires `container=podman`, so image builds land only
on agents that actually have a working engine. Without the capability the build queues with
"no compatible agents" rather than failing on a machine that cannot run containers.

## Verifying from the agent

```bash
podman version          # client, and it should reach the service
podman run --rm hello-world
```

If `podman version` shows only client information, `CONTAINER_HOST` is wrong or the socket is not
mounted.
