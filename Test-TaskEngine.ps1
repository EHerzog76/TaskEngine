cd /Development/TaskEngine/TaskEngine

. Invoke-TaskEngine.ps1 -Action Enqueue -Command test-task-1.ps1 -Arguments "-Sleep 60"

. Invoke-TaskEngine.ps1 -Action GetAll

#Invoke-TaskEngine.ps1 -Action Status -JobId ... 

#Invoke-TaskEngine.ps1 -Action StopTask -JobId ... 
