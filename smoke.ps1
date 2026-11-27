#requires -Version 5.1
[CmdletBinding()]
param(
    [string]$BaseUrl = 'http://localhost:8080',
    [switch]$CheckDependencies,
    [switch]$CheckRestart
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Net.Http
$client = New-Object System.Net.Http.HttpClient
$client.Timeout = [TimeSpan]::FromSeconds(20)
function Request([string]$Method, [string]$Path, $Body = $null, [int]$Expected = 200) {
    $message = New-Object System.Net.Http.HttpRequestMessage
    $message.Method = New-Object System.Net.Http.HttpMethod($Method)
    $message.RequestUri = [Uri]"$BaseUrl$Path"
    if ($null -ne $Body) {
        $message.Content = New-Object System.Net.Http.StringContent(($Body | ConvertTo-Json -Compress), [Text.Encoding]::UTF8, 'application/json')
    }
    $response = $client.SendAsync($message).GetAwaiter().GetResult()
    try {
        $text = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
        if ([int]$response.StatusCode -ne $Expected) { throw "$Method $Path expected $Expected, got $([int]$response.StatusCode): $text" }
        $data = if ($text) { $text | ConvertFrom-Json } else { $null }
        $cache = if ($response.Headers.Contains('X-Cache')) { ($response.Headers.GetValues('X-Cache') -join ',') } else { '' }
        Write-Host "PASS $Method $Path -> $Expected $cache"
        return @{ Data = $data; Cache = $cache }
    } finally { $response.Dispose(); $message.Dispose() }
}
function Parallel-Requests($Specs, [int]$TimeoutSeconds = 10) {
    $pending = @()
    $watch = [Diagnostics.Stopwatch]::StartNew()
    try {
        foreach ($spec in $Specs) {
            $message = New-Object System.Net.Http.HttpRequestMessage
            $message.Method = New-Object System.Net.Http.HttpMethod($spec.Method)
            $message.RequestUri = [Uri]"$BaseUrl$($spec.Path)"
            if ($null -ne $spec.Body) {
                $message.Content = New-Object System.Net.Http.StringContent(($spec.Body | ConvertTo-Json -Compress), [Text.Encoding]::UTF8, 'application/json')
            }
            $pending += @{ Message=$message; Task=$client.SendAsync($message); Spec=$spec }
        }
        $results = @()
        foreach ($p in $pending) {
            $remaining = [Math]::Max(1, [int](1000 * $TimeoutSeconds - $watch.ElapsedMilliseconds))
            if (-not $p.Task.Wait($remaining)) { throw "Parallel batch exceeded ${TimeoutSeconds}s" }
            $response = $p.Task.GetAwaiter().GetResult()
            $text = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
            $status = [int]$response.StatusCode
            if ($p.Spec.Expected -and $status -ne $p.Spec.Expected) { throw "Parallel $($p.Spec.Method) $($p.Spec.Path): $status $text" }
            $results += @{ Status=$status; Data=$(if ($text) { $text | ConvertFrom-Json } else { $null }) }
        }
        Write-Host "PASS parallel batch ($($pending.Count) requests) statuses=$($results.Status -join ',') elapsed=$($watch.ElapsedMilliseconds)ms"
        return $results
    } finally {
        foreach ($p in $pending) {
            if ($p.Task.IsCompleted -and -not $p.Task.IsFaulted -and -not $p.Task.IsCanceled) { $p.Task.Result.Dispose() }
            $p.Message.Dispose()
        }
    }
}
function Assert($Condition, [string]$Message) { if (-not $Condition) { throw $Message } }
function Compose([string[]]$Arguments) {
    & docker compose --project-directory $PSScriptRoot @Arguments
    if ($LASTEXITCODE -ne 0) { throw "docker compose $Arguments failed" }
}
function Wait-Healthy {
    for ($i = 0; $i -lt 60; $i++) {
        try {
            foreach ($port in @(5081,5082,5083)) {
                $r = $client.GetAsync("http://localhost:$port/health").GetAwaiter().GetResult()
                try { if (-not $r.IsSuccessStatusCode) { throw 'not ready' } } finally { $r.Dispose() }
            }
            $null = Request GET /health
            return
        } catch { Start-Sleep -Seconds 2 }
    }
    throw 'Services did not become healthy'
}
$faction = $null; $book = $null; $loan = $null; $newLoan = $null; $outageBook = $null
try {
    Wait-Healthy
    $null = Request GET /factions
    $null = Request GET /books
    $null = Request GET /loans
    $null = Request GET /factions/2147483647 $null 404
    $null = Request GET /books/2147483647 $null 404
    $null = Request GET /loans/2147483647 $null 404
    $null = Request POST /factions @{name=''} 400
    $null = Request POST /books @{title='bad'; factionId=2147483647} 400
    $null = Request POST /loans @{bookId=2147483647; reader='test'} 400
    $null = Request POST /loans @{bookId=1; reader=''} 400
    $tag = [Guid]::NewGuid().ToString('N')
    $faction = (Request POST /factions @{name="Smoke-$tag"; description='test'} 201).Data
    $r = Request GET "/factions/$($faction.id)"
    Assert ($r.Cache -eq 'MISS') 'First read must query SQL'
    $r = Request GET "/factions/$($faction.id)"
    Assert ($r.Cache -eq 'HIT') 'Second read must use Redis'
    $null = Request GET /factions
    $null = Request PUT "/factions/$($faction.id)" @{name="Updated-$tag"; description='updated'}
    $r = Request GET "/factions/$($faction.id)"
    Assert ($r.Cache -eq 'MISS' -and $r.Data.name -eq "Updated-$tag") 'Item invalidation failed'
    $r = Request GET /factions
    Assert ($r.Cache -eq 'MISS') 'List invalidation failed'
    for ($round = 0; $round -lt 4; $round++) {
        $specs = @(
            @{Method='GET'; Path='/factions'; Expected=200},
            @{Method='GET'; Path="/factions/$($faction.id)"; Expected=200},
            @{Method='PUT'; Path="/factions/$($faction.id)"; Body=@{name="Concurrent-$round-$tag"; description='race'}; Expected=200},
            @{Method='GET'; Path='/factions'; Expected=200}
        )
        $null = Parallel-Requests $specs
        foreach ($fresh in 1..2) {
            $r = Request GET "/factions/$($faction.id)"
            Assert ($r.Data.name -eq "Concurrent-$round-$tag") 'Stale item after concurrent mutation'
            $r = Request GET /factions
            Assert (($r.Data | Where-Object id -eq $faction.id).name -eq "Concurrent-$round-$tag") 'Stale list after concurrent mutation'
        }
    }
    $null = Request PUT "/factions/$($faction.id)" @{name="Updated-$tag"; description='updated'}
    $book = (Request POST /books @{title="Book-$tag"; factionId=$faction.id} 201).Data
    $null = Request PUT "/books/$($book.id)" @{title="Updated book-$tag"; factionId=$faction.id}
    $null = Request GET "/books/$($book.id)"
    if ($CheckDependencies) {
        # Existing book + stopped Factions must prevent creation: Loans really calls Books,
        # and Books really calls Factions, even when the faction had a Redis cache hit.
        try {
            Compose @('stop','factions')
            $null = Request POST /loans @{bookId=$book.id; reader='chain-test'} 503
        } finally {
            Compose @('start','factions')
            Wait-Healthy
        }
        $null = Request GET "/factions/$($faction.id)"
        $null = Request GET /factions
        try {
            # Pause preserves old cache entries and exercises a real timeout, not just connection refusal.
            Compose @('pause','redis')
            $initial = Parallel-Requests @(1..8 | ForEach-Object { @{Method='GET'; Path="/factions/$($faction.id)"; Expected=200} }) 8
            foreach ($item in $initial) { Assert ($item.Data.name -eq "Updated-$tag") 'Initial outage read failed' }
            $null = Request PUT "/factions/$($faction.id)" @{name="Outage-$tag"; description='redis paused'}
            $specs = @(1..8 | ForEach-Object { @{Method='GET'; Path="/factions/$($faction.id)"; Expected=200} })
            $specs += @{Method='POST'; Path='/books'; Body=@{title="Outage-$tag"; factionId=$faction.id}; Expected=201}
            $batch = Parallel-Requests $specs 8
            $outageBook = $batch[-1].Data
            foreach ($item in $batch[0..7]) { Assert ($item.Data.name -eq "Outage-$tag") 'Redis outage returned stale faction' }
        } finally {
            Compose @('unpause','redis')
            Wait-Healthy
        }
        Start-Sleep -Seconds 21
        foreach ($fresh in 1..2) {
            $r = Request GET "/factions/$($faction.id)"
            Assert ($r.Data.name -eq "Outage-$tag") 'Stale item after Redis recovery'
            $r = Request GET /factions
            Assert (($r.Data | Where-Object id -eq $faction.id).name -eq "Outage-$tag") 'Stale list after Redis recovery'
        }
        $null = Request DELETE "/books/$($outageBook.id)" $null 204
        $outageBook = $null
        $null = Request PUT "/factions/$($faction.id)" @{name="Updated-$tag"; description='updated'}
    }
    $batch = Parallel-Requests @(
        @{Method='POST'; Path='/loans'; Body=@{bookId=$book.id; reader="Reader-$tag"}},
        @{Method='POST'; Path='/loans'; Body=@{bookId=$book.id; reader="Reader-$tag"}}
    )
    $loan = ($batch | Where-Object Status -eq 201).Data
    Assert (($batch.Status | Sort-Object) -join ',' -eq '201,409') 'Concurrent loans must produce exactly 201 and 409'
    $null = Request POST /loans @{bookId=$book.id; reader='duplicate'} 409
    $null = Request DELETE "/books/$($book.id)" $null 409
    $null = Request DELETE "/factions/$($faction.id)" $null 409
    $null = Request GET "/loans/$($loan.id)"
    if ($CheckRestart) {
        Compose @('restart','db','redis','factions','books','loans','gateway')
        Wait-Healthy
        $r = Request GET "/factions/$($faction.id)"
        Assert ($r.Data.name -eq "Updated-$tag") 'Faction lost after restart'
        $r = Request GET "/books/$($book.id)"
        Assert ($r.Data.factionId -eq $faction.id) 'Book lost after restart'
        $r = Request GET "/loans/$($loan.id)"
        Assert ($r.Data.reader -eq "Reader-$tag") 'Loan lost after restart'
    }
    $r = Request PUT "/loans/$($loan.id)" @{returned=$true}
    Assert ($r.Data.returned) 'Return failed'
    $null = Request PUT "/loans/$($loan.id)" @{} 400
    $r = Request GET "/loans/$($loan.id)"
    Assert ($r.Data.returned) 'Empty return request changed state'
    $newLoan = (Request POST /loans @{bookId=$book.id; reader='next-reader'} 201).Data
    $null = Request PUT "/loans/$($loan.id)" @{returned=$false} 409
    $r = Request GET "/loans/$($loan.id)"
    Assert ($r.Data.returned) 'Conflicting reactivation changed old loan'
    $r = Request GET "/loans/$($newLoan.id)"
    Assert (-not $r.Data.returned) 'New loan must remain active'
    $null = Request DELETE "/loans/$($newLoan.id)" $null 204
    $newLoan = $null
    $null = Request DELETE "/loans/$($loan.id)" $null 204
    $null = Request GET "/loans/$($loan.id)" $null 404
    $loan = $null
    $null = Request DELETE "/books/$($book.id)" $null 204
    $null = Request GET "/books/$($book.id)" $null 404
    $book = $null
    $id = $faction.id
    $null = Request DELETE "/factions/$id" $null 204
    $null = Request GET "/factions/$id" $null 404
    $r = Request GET /factions
    Assert (-not ($r.Data | Where-Object id -eq $id)) 'Deleted faction still in cached list'
    $faction = $null
    Write-Host 'SMOKE PASSED'
} finally {
    # Remove only records created by this run, never reset the database/volume.
    foreach ($entry in @(@('loans',$newLoan), @('loans',$loan), @('books',$outageBook), @('books',$book), @('factions',$faction))) {
        if ($null -ne $entry[1]) {
            try { $null = Request DELETE "/$($entry[0])/$($entry[1].id)" $null 204 } catch { Write-Warning $_ }
        }
    }
    $client.Dispose()
}
