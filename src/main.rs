//! Sottovoce CLI entry point.

use anyhow::Result;
use clap::Parser;

fn main() -> Result<()> {
    let cli = sottovoce::cli::Cli::parse();
    sottovoce::cli::run(cli)
}
