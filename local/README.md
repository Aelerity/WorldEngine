# Machine-local configuration

Files in this directory are ignored except for this README and the example template.

Copy Local.Build.props.example to Local.Build.props and replace the placeholder path when CS2_GAME_PATH is not set. Never commit the real file: it may contain a machine-specific Steam library path.

Environment variables take precedence in scripts/verify-env.ps1. MSBuild projects can consume either the imported CS2GamePath property or the derived CS2ManagedPath and CS2ToolPath properties.

