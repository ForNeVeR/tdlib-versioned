// SPDX-FileCopyrightText: 2025-2026 Friedrich von Never <friedrich@fornever.me>
//
// SPDX-License-Identifier: BSL-1.0

#r "nuget: MedallionShell, 1.6.2"
#r "nuget: Fenrir.Git, 1.1.1"

open System
open System.Collections.Generic
open System.Globalization
open System.IO
open System.Text
open Fenrir.Git
open Fenrir.Git.Metadata
open JetBrains.Lifetimes
open Medallion.Shell
open TruePath

let upstreamRepoRemote = "https://github.com/tdlib/td.git"

let command =
    Command.Run(
        "git",
        "ls-remote", "--tags", upstreamRepoRemote
    ).Result
if not command.Success then
    failwithf $"git ls-remote failed with exit code {command.ExitCode}."

let extractTagName(ref: string) =
    let prefix = "refs/tags/"
    if ref.StartsWith prefix then ref.Substring prefix.Length
    else failwithf $"Cannot parse ref: \"{ref}\"."

let tags =
    command.StandardOutput.Split("\n", StringSplitOptions.RemoveEmptyEntries ||| StringSplitOptions.TrimEntries)
    |> Array.map(fun line ->
        let components = line.Split('\t', 2)
        match components with
        | [| commit; tag |] -> extractTagName tag, commit
        | _ -> failwithf $"Cannot parse git ls-remote output: \"{line}\"."
    )

let dotGit = AbsolutePath(__SOURCE_DIRECTORY__) / "../.git" |> LocalPath
let index = PackIndex(Lifetime.Eternal, dotGit)

[<CLIMutable>]
type ReleaseMetadata = {
    Tag: string
    Commit: string
    Date: string | null
    Source: string
    Comment: string | null
}

open System.Text.Json

let releasesJsonPath = Path.Combine(__SOURCE_DIRECTORY__, "../data/releases.json")

let previousReleases =
    File.ReadAllText releasesJsonPath
    |> JsonSerializer.Deserialize<ReleaseMetadata[]>

// New versions are only discovered by the upstream tags. The versions derived from the commit data earlier are preserved,
// since the corresponding tags are already published.
let metaFromCommits =
    previousReleases
    |> Seq.filter(fun x -> x.Source = "derived-from-commit-data")
    |> Seq.map(fun x -> x.Tag, x.Commit)
    |> Seq.toArray
let metaFromExistingTags = tags
// Manual entries take precedence over the upstream tags.
let metaFromExistingReleases = previousReleases |> Seq.filter(fun x -> x.Source = "manual") |> Seq.toArray

printfn $"Producing result from {metaFromCommits.Length} releases derived from commits earlier, {metaFromExistingTags.Length} releases derived from tags, and {metaFromExistingReleases.Length} releases created manually."

let tagToVersion(tag: string) =
    if not <| tag.StartsWith "v" then failwithf $"Unexpected tag name: {tag}."
    Version.Parse(tag.Substring 1)

let getAuthorDate(commit: Commit): DateTimeOffset =
    match commit.Body.Rest |> Seq.filter(fun x -> x.StartsWith "author ") |> Seq.tryHead with
    | None -> failwithf $"Cannot find author line in the commit body of commit {commit.Hash}."
    | Some authorLine ->

    let timeOffsetSeparator = authorLine.LastIndexOf ' '
    if timeOffsetSeparator = -1 then failwithf $"Incorrect author line format: \"{authorLine}\"."
    let timeSeparator = authorLine.LastIndexOf(' ', timeOffsetSeparator - 1)
    if timeSeparator = -1 then failwithf $"Incorrect author line format: \"{authorLine}\"."
    let time = int64(authorLine.Substring(timeSeparator + 1, timeOffsetSeparator - timeSeparator - 1))
    let offset = authorLine.Substring(timeOffsetSeparator + 1)
    if offset[0] <> '+' && offset[0] <> '-' then failwithf $"Invalid time zone offset value: \"{offset}\"."
    let offsetSign = int64 offset |> Math.Sign |> float
    let offsetValue = TimeSpan.ParseExact(offset.Substring(1), "hhmm", CultureInfo.InvariantCulture)
    DateTimeOffset.FromUnixTimeSeconds(time).ToOffset(offsetValue * offsetSign)

let releases =
    let getCommitDate hash = task {
        let! commit = Commits.ReadCommit(index, dotGit, Sha1Hash.OfHexString hash)
        return getAuthorDate commit
    }

    let dict = Dictionary()
    for tag, commit in metaFromCommits do dict[tag] <- {| Commit = commit; Source = "derived-from-commit-data"; Comment = null |}
    for tag, commit in metaFromExistingTags do
        match dict.TryGetValue tag with
        | false, _ -> dict[tag] <- {| Commit = commit; Source = "tag"; Comment = null |}
        | true, x when x.Commit = commit -> dict[tag] <- {| Commit = commit; Source = "tag"; Comment = null |}
        | true, x ->
            printfn $"Replacing commit {x} (recorded earlier) with commit {commit} (determined by upstream tag)."
            dict[tag] <- {| Commit = commit; Source = "tag"; Comment = null |}

    for release in metaFromExistingReleases do
        match dict.TryGetValue release.Tag with
        | false, _ -> dict[release.Tag] <- {| Commit = release.Commit; Source = "manual"; Comment = release.Comment |}
        | true, x when x.Commit = release.Commit ->
            dict[release.Tag] <- {| Commit = release.Commit; Source = "manual"; Comment = release.Comment |}
        | true, x ->
            printfn $"Replacing commit {x} (recorded earlier or determined by upstream tag) with commit {release.Commit} (determined manually)."
            dict[release.Tag] <- {| Commit = release.Commit; Source = "manual"; Comment = release.Comment |}

    dict
    |> Seq.map(fun kvp ->
        let tag = kvp.Key
        let info = kvp.Value
        let hash = info.Commit
        { Tag = tag
          Commit = hash
          Date = (getCommitDate hash).Result.ToString "o"
          Source = info.Source
          Comment = info.Comment }
    )
    |> Seq.sortBy(fun x -> tagToVersion x.Tag)
    |> Seq.toArray

printfn $"Resulting set: {releases.Length} releases."

let options = JsonSerializerOptions(WriteIndented = true)
let jsonString = JsonSerializer.Serialize(releases, options) + "\n"
File.WriteAllText(releasesJsonPath, jsonString)

let prevReleaseTags = previousReleases |> Seq.map _.Tag |> Set.ofSeq
let newReleaseTags = releases |> Seq.map _.Tag |> Set.ofSeq
let removedReleases = prevReleaseTags - newReleaseTags |> Seq.sortBy tagToVersion |> Seq.toArray
let addedReleases = newReleaseTags - prevReleaseTags |> Seq.sortBy tagToVersion |> Seq.toArray

let prevRelMap = previousReleases |> Seq.map(fun r -> r.Tag, r.Commit) |> Map.ofSeq
let newRelMap = releases |> Seq.map(fun r -> r.Tag, r.Commit) |> Map.ofSeq

let changedReleases =
    previousReleases |> Seq.map(
        fun p ->
            match Map.tryFind p.Tag newRelMap with
            | None -> None
            | Some commit when commit = p.Commit -> None
            | Some _ -> Some p.Tag
    ) |> Seq.collect Option.toArray
    |> Seq.sortBy tagToVersion
    |> Seq.toArray

let gitHubOutput = Environment.GetEnvironmentVariable "GITHUB_OUTPUT"
let summary =
    match removedReleases.Length, addedReleases.Length, changedReleases.Length with
    | 0, 0, 0 -> "<no changes>"
    | 0, 1, 0 -> $"Add release {Seq.exactlyOne addedReleases}"
    | r, a, c ->
        let capitalize(s: string) =
            s[0].ToString().ToUpperInvariant() + s.Substring 1
        [|
            if r > 0 then $"removed {r} releases"
            if a > 0 then $"added {a} releases"
            if c > 0 then $"changed {c} releases"
        |] |> String.concat ", " |> capitalize
let detailedDescription =
    let sb = StringBuilder()
    let appendLine x = sb.Append $"{x}\n" |> ignore
    for tag in removedReleases do
        appendLine $"- remove release {tag}"
    for tag in addedReleases do
        appendLine $"- add release {tag}"
    for tag in changedReleases do
        appendLine $"- changed release {tag} from {prevRelMap[tag]} to {newRelMap[tag]}"
    sb.ToString()

let commitMessage = summary + "\n\n" + detailedDescription

let writeResults() =
    let output = Environment.GetEnvironmentVariable "GITHUB_OUTPUT" |> Option.ofObj
    use outputStream =
        match output with
        | None ->
            printfn "No GITHUB_OUTPUT env var provided, results will be written to the stdard output."
            Console.OpenStandardOutput()
        | Some path -> File.OpenWrite path

    use writer = new StreamWriter(outputStream)
    let serializeParameter key (value: string) =
        if value.Contains("\n") then
            let delimiter = Guid.NewGuid()
            writer.Write $"{key}<<{delimiter}\n{value}\n{delimiter}\n"
        else
            writer.Write $"{key}={value}\n"
    serializeParameter "title" summary
    serializeParameter "commit-message" commitMessage
    serializeParameter "body" detailedDescription

writeResults()
