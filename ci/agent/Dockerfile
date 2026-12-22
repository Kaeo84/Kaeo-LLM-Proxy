# TeamCity build agent with the toolchain the Kaeo LLM Proxy Linux pipeline needs.
#
#   .NET SDK 11  -> ci/steps/linux-build.sh (the cross-platform compile check)
#   podman       -> ci/steps/image.sh, smoke.sh, publish-image.sh
#
# The podman here is the *client*. Builds are dispatched to the host's podman service through a
# mounted socket (CONTAINER_HOST below), which is what keeps the agent container unprivileged:
# no nested VM, no DinD sidecar, and the image layers land in the host's storage where the
# container cache actually survives between builds. Override CONTAINER_HOST if the socket lives
# somewhere else, e.g. the rootless /run/user/<uid>/podman/podman.sock.
#
# The image build itself needs no .NET on the agent -- the SDK lives in the Dockerfile's build
# stage -- but the compile-check step does, and both run on the same agent.
FROM jetbrains/teamcity-agent:latest

USER root

# libicu-dev pulls the matching runtime ICU library whatever the Ubuntu release underneath;
# Debian slim is not an option here because this base image is Ubuntu.
RUN apt-get update \
	&& apt-get install -y --no-install-recommends curl ca-certificates libicu-dev podman \
	&& rm -rf /var/lib/apt/lists/*

# The repository pins SDK 11.0.x via global.json (rollForward: latestFeature). bash, not sh:
# dotnet-install.sh uses bash-only redirection and this image's /bin/sh is dash.
RUN curl -fsSL https://dot.net/v1/dotnet-install.sh -o /tmp/dotnet-install.sh \
	&& bash /tmp/dotnet-install.sh --channel 11.0 --install-dir /usr/share/dotnet \
	&& rm -f /tmp/dotnet-install.sh \
	&& ln -sf /usr/share/dotnet/dotnet /usr/local/bin/dotnet
ENV DOTNET_ROOT=/usr/share/dotnet

ENV CONTAINER_HOST=unix:///var/run/podman/podman.sock
