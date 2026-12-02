# Privacy

AI Memory Agent processes supported conversation data on the user's device. It
does not send conversation content to the developer or an analytics provider.

AI-assisted memory extraction is optional and disabled by default. When the user
enables it and enters an OpenAI API key, conversation text is sent to the OpenAI
API to produce memory candidates, under OpenAI's own terms. The key is stored
locally, encrypted with Windows DPAPI for the current user. A local rule-based
extractor remains available without any network access.

The long-term memory vault is plain text in a folder the user chooses. If that
folder is synced by a cloud storage client, the sync provider receives those
files.

Raw data, derived data, settings, control state, and search indexes are local
application data. They must not be committed, attached to issues, or included in
bug reports. Use synthetic data when reporting a problem.

This repository does not provide a public installer or update service. Recheck
this policy before using a modified build that adds networking, telemetry,
external providers, or a new update channel.
