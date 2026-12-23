# Personalize MX Agents

Assign Workspace 1 and Workspace 2 to keys in Options+. Each workspace can use a different GitHub owner, display name and PNG icon. Run these examples from the extracted companion folder with your own owner names and icon path. On Windows use `py -3` instead of `python3`.

```sh
python3 profiles.py set 1 example-studio --name "My Studio" --icon studio.png
python3 profiles.py set 2 example-user --name Personal
python3 profiles.py workflow 1 example-studio/app/build.yml
python3 profiles.py list
```

Reload MX Agents after changes. Owner names match GitHub remotes. Display names can use up to 32 characters. Use a square PNG up to 1024 × 1024 pixels and 1 MiB. The tool copies it into your local settings. Repeating `set` for the same owner keeps the existing icon unless you supply another or use `--no-icon`.

CI slots 1 to 9 accept the workflow filename from the repository’s .github/workflows directory. Clear assignments with `python3 profiles.py clear-workflow 1` or `python3 profiles.py clear 2`. Clearing a workspace leaves CI slots intact.

Files stay in `~/.mx-keypad`. The two lines of `owners.txt` hold an owner and optional tab-separated name. Icons are `workspace1.png` and `workspace2.png`. Each line of `workflows.txt` maps to one CI key. Blank lines preserve empty slots. These settings do not change GitHub authentication.
