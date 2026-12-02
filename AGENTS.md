# Hrbtool release executable

Whenever you build or publish a release executable for the user, put the verified standalone Windows executable at `dist/Hrbtool.exe`. The user's desktop shortcut points to this exact path and filename.

Use a staging directory for the publish step if needed, then replace `dist/Hrbtool.exe` after a successful build. Verify that the executable at the shortcut target is the new build. Deliver and link that exact file. A versioned name or directory is not a substitute.

Before building a release for the user, increment the app version in `src/Hrbtool.Cli/Hrbtool.Cli.csproj`. Use the version the user requests, or increment the patch version by default. Verify the executable reports the new version and any release ZIP contains that exact executable.

## Dashboard interface

Prefer clear icons for familiar actions and states, including arrows for incoming and outgoing combat events. Give icon-only UI accessible labels and a tooltip where appropriate.

## Discord release announcements

When asked for Hrbtool release notes or a Discord announcement, write the announcement in English and put the complete, ready-to-paste Discord Markdown in a single fenced code block. Include the release version, the requested comparison version when applicable, and concise bullets about verified user-facing changes with bold feature names. Keep any conversation with the user outside the code block.
