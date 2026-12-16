//! Optional Linux comparison. Link against the same Release artifacts as the local LayerFS CLI.
//! The parent imports the shared seed and verifies each result after timing via project export.
use layerfs_protocol::sdk::SdkValue as Value;
use std::io::{self, BufRead, Write};
use std::path::Path;
use std::time::Instant;

fn main() {
    let root = std::env::var("LAYERFS_ROOT").expect("private LayerFS root");
    let call = |name, args| {
        layerfs_api::call(Some(Path::new(&root)), name, args, &mut |_| {}).expect("SDK call")
    };
    for request in io::stdin().lock().lines() {
        let line = request.unwrap();
        let mut fields = line.split_whitespace();
        let branch = fields.next().unwrap();
        let dirty: usize = fields.next().unwrap().parse().unwrap();
        let cycles: usize = fields.next().unwrap().parse().unwrap();
        let seed = fields.next().unwrap();
        assert!(fields.next().is_none() && cycles > 0 && dirty > 0);
        let start = Instant::now();
        let fork = call("branch.fork", Value::map([
            ("project", Value::text("apply/tree")), ("name", Value::text(branch)),
            ("from", Value::text("main")),
        ]));
        let mut head = fork.get_text("commit").unwrap().to_owned();
        assert_eq!(head, seed);
        let fork_ms = start.elapsed().as_secs_f64() * 1000.0;
        let mut times = Vec::with_capacity(cycles);
        for label in 1..=cycles {
            let edit = Instant::now();
            let changes = (0..dirty).map(|i| Value::map([
                ("op", Value::text("write")),
                ("path", Value::text(format!("/d{}/f{i}", i / 100))),
                ("content", Value::text(format!("{i:08X}{label:08X}{}", "x".repeat(1008)))),
            ])).collect();
            let result = call("file.apply", Value::map([
                ("project", Value::text("apply/tree")), ("branch", Value::text(branch)),
                ("expected", Value::text(&head)), ("changes", Value::List(changes)),
            ]));
            assert!(!result.get_bool("unchanged") && !result.get_bool("merged"));
            let committed = result.get_text("commit").unwrap();
            assert_ne!(committed, head);
            head = committed.to_owned();
            times.push(edit.elapsed().as_secs_f64() * 1000.0);
        }
        let total = start.elapsed().as_secs_f64() * 1000.0;
        let next: f64 = times[1..].iter().sum();
        println!("{head} {fork_ms:.6} {:.6} {next:.6} {total:.6}", times[0]);
        io::stdout().flush().unwrap();
    }
}
