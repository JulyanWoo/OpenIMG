
$asm = [System.Reflection.Assembly]::LoadFrom("rust/compat/bin/Debug/net10.0/OpenCvSharp.dll")
$nm = $asm.GetType("OpenCvSharp.Internal.NativeMethods")
$patterns = @("*findContours*", "*boundingRect*", "*contourArea*", "*HoughLines*", "*CLAHE*", "*morphologyEx*", "*getStructuringElement*", "*kmeans*", "*cvtColor*", "*GaussianBlur*", "*Canny*")
$methods = $nm.GetMethods([System.Reflection.BindingFlags]"Public,NonPublic,Static") | Where-Object {
    $name = $_.Name
    foreach ($p in $patterns) {
        if ($name -like $p) { return $true }
    }
    return $false
}
foreach ($m in $methods) {
    $params = ($m.GetParameters() | ForEach-Object { "$($_.ParameterType.Name) $($_.Name)" }) -join ", "
    Write-Output "$($m.ReturnType.Name) $($m.Name)($params)"
}
