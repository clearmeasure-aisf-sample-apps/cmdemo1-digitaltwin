output "project_id" {
  value = local.project_id
}

output "project_url" {
  value = "${var.octopus_url}/app#/${var.space_id}/projects/${var.project_name}"
}

output "lifecycle_id" {
  value = octopusdeploy_lifecycle.twin.id
}
