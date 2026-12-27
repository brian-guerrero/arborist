using Arborist.CLI.Errors;

namespace Arborist.CLI.Shell;

internal static class ShellScripts
{
    public static string Get(string shell) => shell switch
    {
        "bash" => Bash,
        "zsh" => Zsh,
        "fish" => Fish,
        "pwsh" or "powershell" => PowerShell,
        _ => throw new ArbException(
            "bad-usage",
            $"Unsupported shell '{shell}'.",
            "Supported shells are bash, zsh, fish, and pwsh.",
            2),
    };

    private const string Bash = """
        # arborist shell integration for bash (arb init bash)
        # go/cd keep the terminal attached to arb (the interactive picker renders on it) and
        # read the chosen directory from ARB_RESULT_FILE instead of capturing stdout, which
        # would disable the picker.
        arb() {
            if [ "$1" = "go" ] || [ "$1" = "cd" ]; then
                local __arb_sub="$1" __arb_t __arb_dir __arb_rc
                if [ "$__arb_sub" = "cd" ]; then
                    __arb_sub="path"
                fi
                __arb_t="$(mktemp)"
                if ARB_RESULT_FILE="$__arb_t" command arb "$__arb_sub" "${@:2}"; then
                    __arb_dir="$(<"$__arb_t")"
                    rm -f "$__arb_t"
                    if [ -n "$__arb_dir" ]; then
                        builtin cd "$__arb_dir"
                    else
                        echo "arb: no directory was resolved" >&2
                        return 1
                    fi
                else
                    __arb_rc=$?
                    rm -f "$__arb_t"
                    return "$__arb_rc"
                fi
            else
                command arb "$@"
            fi
        }

        _arb_complete() {
            local cur word groves repos
            COMPREPLY=()
            cur="${COMP_WORDS[COMP_CWORD]}"
            groves="$(command arb status --json 2>/dev/null | sed -n 's/.*"name":"\([^"]*\)".*/\1/p' | tr '\n' ' ')"
            if [ "${COMP_WORDS[1]}" = "path" ] && [ "$COMP_CWORD" -ge 3 ]; then
                local target="${COMP_WORDS[2]}"
                repos="$(command arb status --json "$target" 2>/dev/null | sed -n 's/.*"repo":"\([^"]*\)".*/\1/p' | tr '\n' ' ')"
                COMPREPLY=( $(compgen -W "$repos" -- "$cur") )
            elif [ "$COMP_CWORD" -eq 2 ]; then
                case "${COMP_WORDS[1]}" in
                    go|path|status|open|sync|rebase)
                        COMPREPLY=( $(compgen -W "$groves" -- "$cur") ) ;;
                esac
            fi
        }
        complete -F _arb_complete arb
        """;

    private const string Zsh = """
        # arborist shell integration for zsh (arb init zsh)
        # go/cd keep the terminal attached to arb (the interactive picker renders on it) and
        # read the chosen directory from ARB_RESULT_FILE instead of capturing stdout, which
        # would disable the picker.
        arb() {
            if [[ "$1" == "go" || "$1" == "cd" ]]; then
                local __arb_sub="$1" __arb_t __arb_dir __arb_rc
                if [[ "$__arb_sub" == "cd" ]]; then
                    __arb_sub="path"
                fi
                __arb_t="$(mktemp)"
                if ARB_RESULT_FILE="$__arb_t" command arb "$__arb_sub" "${@:2}"; then
                    __arb_dir="$(<"$__arb_t")"
                    rm -f "$__arb_t"
                    if [[ -n "$__arb_dir" ]]; then
                        builtin cd "$__arb_dir"
                    else
                        echo "arb: no directory was resolved" >&2
                        return 1
                    fi
                else
                    __arb_rc=$?
                    rm -f "$__arb_t"
                    return "$__arb_rc"
                fi
            else
                command arb "$@"
            fi
        }

        _arb() {
            local -a groves repos
            groves=(${(f)"$(command arb status --json 2>/dev/null | sed -n 's/.*"name":"\([^"]*\)".*/\1/p')"})
            if [[ "$words[2]" == "path" && $CURRENT -ge 4 ]]; then
                repos=(${(f)"$(command arb status --json "$words[3]" 2>/dev/null | sed -n 's/.*"repo":"\([^"]*\)".*/\1/p')"})
                _describe 'repository' repos
                return
            fi
            if [[ $CURRENT -eq 3 ]]; then
                case "$words[2]" in
                    go|path|status|open|sync|rebase) _describe 'grove' groves ;;
                esac
            fi
        }
        compdef _arb arb
        """;

    private const string Fish = """
        # arborist shell integration for fish (arb init fish)
        # go/cd keep the terminal attached to arb (the interactive picker renders on it) and
        # read the chosen directory from ARB_RESULT_FILE instead of capturing stdout, which
        # would disable the picker.
        function arb
            if test (count $argv) -ge 1; and test "$argv[1]" = "go" -o "$argv[1]" = "cd"
                set -l sub $argv[1]
                if test "$sub" = "cd"
                    set sub path
                end
                set -l t (mktemp)
                if ARB_RESULT_FILE=$t command arb $sub $argv[2..-1]
                    cd (cat $t)
                    rm -f $t
                else
                    rm -f $t
                    return $status
                end
            else
                command arb $argv
            end
        end

        complete -c arb -f -n '__fish_use_subcommand' -a 'go cd path status new forest grove open sync rebase prune undo prompt doctor skill init'
        complete -c arb -f -n '__fish_seen_subcommand_from go path status open sync rebase' -a '(command arb status --json 2>/dev/null | string match -r \'"name":"[^"]+"\' | string replace -r \'"name":"(.*)"\' \'$1\')'
        complete -c arb -f -n '__fish_seen_subcommand_from path; and __fish_is_nth_token 3' -a '(command arb status --json (commandline -opc)[3] 2>/dev/null | string match -r \'"repo":"[^"]+"\' | string replace -r \'"repo":"(.*)"\' \'$1\')'
        """;

    private const string PowerShell = """
        # arborist shell integration for PowerShell (arb init pwsh)
        # go/cd keep the terminal attached to arb (the interactive picker renders on it) and
        # read the chosen directory from ARB_RESULT_FILE instead of capturing stdout, which
        # would disable the picker.
        function global:arb {
            $exe = (Get-Command -Name arb -All -ErrorAction SilentlyContinue |
                Where-Object { $_.CommandType -eq 'Application' } | Select-Object -First 1).Source
            if (-not $exe) { throw 'arb binary not found on PATH' }
            if ($args.Count -ge 1 -and ($args[0] -eq 'go' -or $args[0] -eq 'cd')) {
                $sub = if ($args[0] -eq 'go') { 'go' } else { 'path' }
                $rest = @()
                if ($args.Count -gt 1) { $rest = $args[1..($args.Count - 1)] }
                $t = [System.IO.Path]::GetTempFileName()
                $old = $env:ARB_RESULT_FILE
                $env:ARB_RESULT_FILE = $t
                try {
                    & $exe $sub @rest
                    if ($LASTEXITCODE -ne 0) { return }
                    $dir = (Get-Content -LiteralPath $t | Select-Object -First 1)
                    if ($dir) { Set-Location $dir }
                } finally {
                    Remove-Item -LiteralPath $t -ErrorAction SilentlyContinue
                    if ($null -ne $old) { $env:ARB_RESULT_FILE = $old } else { Remove-Item Env:ARB_RESULT_FILE -ErrorAction SilentlyContinue }
                }
            } else {
                & $exe @args
            }
        }

        Register-ArgumentCompleter -CommandName arb -ScriptBlock {
            param($wordToComplete, $commandAst, $cursorPosition)
            $tokens = $commandAst.CommandElements | ForEach-Object { $_.Extent.Text }
            $exe = (Get-Command -Name arb -All -ErrorAction SilentlyContinue |
                Where-Object { $_.CommandType -eq 'Application' } | Select-Object -First 1).Source
            if (-not $exe) { return }
            $json = & $exe status --json 2>$null
            if ($LASTEXITCODE -ne 0) { return }
            $names = ($json | ConvertFrom-Json).groves.name
            if ($tokens.Count -ge 3 -and $tokens[1] -eq 'path' -and $tokens.Count -ge 4) {
                $names = (& $exe status --json $tokens[2] 2>$null | ConvertFrom-Json).groves.trees.repo
            }
            $names | Where-Object { $_ -like "$wordToComplete*" } | ForEach-Object {
                [System.Management.Automation.CompletionResult]::new($_, $_, 'ParameterValue', $_)
            }
        }
        """;
}
