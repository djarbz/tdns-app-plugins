#!/usr/bin/env bash

# Exit immediately if a command exits with a non-zero status
set -e

DOTNET_REQUIRED_VERSION=10

echo "===================================================="
echo " Starting Workspace Dependency Setup for .NET ${DOTNET_REQUIRED_VERSION}      "
echo "===================================================="

# Update apt package index
echo "--> Updating package lists..."
sudo apt-get update -y

# Function to check and install standard apt utilities
install_if_missing() {
  PACKAGE=$1
  if ! command -v "$PACKAGE" &>/dev/null; then
    echo "--> Installing $PACKAGE..."
    sudo apt-get install -y "$PACKAGE"
  else
    echo "--> $PACKAGE is already installed."
  fi
}

# Ensure basic development and packaging tools are present
install_if_missing git
install_if_missing zip
install_if_missing unzip
install_if_missing curl

# Handle .NET SDK Installation
echo "--> Checking for .NET ${DOTNET_REQUIRED_VERSION} SDK..."
DOTNET_INSTALLED=false

if command -v dotnet &>/dev/null; then
  DOTNET_VERSION=$(dotnet --version)
  if [[ "$DOTNET_VERSION" == ${DOTNET_REQUIRED_VERSION}.* ]]; then
    echo "--> .NET SDK version $DOTNET_VERSION is already installed."
    DOTNET_INSTALLED=true
  else
    echo "--> Found .NET version ($DOTNET_VERSION), but project requires .NET ${DOTNET_REQUIRED_VERSION}."
  fi
fi

if [ "$DOTNET_INSTALLED" = false ]; then
  echo "--> Registering official Microsoft package repository..."
  # Get Ubuntu version info to fetch the correct repository config
  declare -l UBUNTU_VERSION
  UBUNTU_VERSION=$(lsb_release -rs)

  # Download and install the Microsoft repository package
  curl -sSL "https://packages.microsoft.com/config/ubuntu/${UBUNTU_VERSION}/packages-microsoft-prod.deb" -o microsoft-prod.deb
  sudo dpkg -i microsoft-prod.deb
  rm microsoft-prod.deb

  # Update package lists again now that Microsoft's feed is linked
  sudo apt-get update -y

  echo "--> Installing .NET ${DOTNET_REQUIRED_VERSION} SDK..."
  sudo apt-get install -y dotnet-sdk-${DOTNET_REQUIRED_VERSION}.0
fi

echo "===================================================="
echo " Verification                                       "
echo "===================================================="

echo -n "Git version:    " && git --version
echo -n "Dotnet version: " && dotnet --version
echo -n "Zip version:    " && zip --version | head -n 1

echo "----------------------------------------------------"
echo " Success! Environment is ready for plugin development. "
echo "===================================================="
