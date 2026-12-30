# check=skip=InvalidDefaultArgInFrom

# LABELER_IMAGE has no default: the release workflow must pass the verified upstream digest.
# Adds MaddyBot's operator Terms and Privacy notices (terms.html, privacy.html) to the verified stock labeler host.
# Build from the repository root, passing the verified upstream image by digest:
#   docker build --platform linux/amd64 --file src/MaddyBot.Labeler.Pages/Dockerfile \
#     --build-arg LABELER_IMAGE=ghcr.io/blowdart/idunno-bluesky-labeler-postgresql@sha256:<digest> .
ARG LABELER_IMAGE

FROM ${LABELER_IMAGE}
# The notices are root-owned and read-only (0555, because BuildKit applies the mode to the new directories too and they need search permission); the stock host keeps running as its own non-root user.
# The host reads these HTML fragments once at startup and uses them in place of its built-in
# Terms and Privacy pages. A missing or empty file stops startup, so a bad image never goes live.
COPY --chown=0:0 --chmod=0555 src/MaddyBot.Labeler.Pages/terms.html src/MaddyBot.Labeler.Pages/privacy.html /etc/labeler/notices/
ENV LabelerUI__TermsFile=/etc/labeler/notices/terms.html \
    LabelerUI__PrivacyFile=/etc/labeler/notices/privacy.html
